using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Rokat.Media.Capture;
using Rokat.Media.Frames;
using Rokat.Media.Native.MiniAudio;

namespace Rokat.Media.Audio;

/// <summary>Mixes bounded remote and local audio tracks directly into a MiniAudio playback callback.</summary>
public sealed partial class MiniAudioPlaybackMixer : IAudioPlaybackMixer, IAudioRenderReferenceSource,
    IAudioOutputVolumeControl, IAudioComfortNoiseControl, IMediaQueueDiagnostics
{
    private readonly Lock _sync = new();
    private readonly MiniAudioContext _context;
    private readonly AudioPlaybackMixerOptions _options;
    private readonly PlaybackComfortNoise _comfortNoise;
    private readonly Dictionary<string, MiniAudioPlaybackTrack> _tracks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float> _pendingGains = new(StringComparer.Ordinal);
    private MiniAudioPlaybackTrack[] _renderTracks = [];
    private LocalSound[] _renderSounds = [];

    private readonly Channel<AudioFrame> _renderReference = Channel.CreateBounded<AudioFrame>(
        new BoundedChannelOptions(6)
        {
            SingleReader = false,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false
        }, static frame => frame.Dispose());

    private long _renderSamples;
    private int _referenceReader;
    private readonly Lock _referenceSync = new();
    private int _referenceEnabled;
    private int _referenceGeneration;
    private int _outputRouteVersion;
    private MiniAudioDevice? _device;
    private OutputPeakLimiter? _outputLimiter;
    private string? _outputDeviceId;
    private volatile bool _deafened;
    private float _outputGain = 1f;
    private int _disposed;

    public MiniAudioPlaybackMixer(AudioPlaybackMixerOptions? options = null)
    {
        _options = options ?? new AudioPlaybackMixerOptions();
        _options.Validate();
        _comfortNoise = new PlaybackComfortNoise(_options.SampleRate, _options.Channels);
        _context = new MiniAudioContext();
    }

    public bool IsStarted
    {
        get
        {
            lock (_sync) return _device?.IsStarted == true;
        }
    }

    public int OutputRouteVersion => Volatile.Read(ref _outputRouteVersion);

    public IReadOnlyList<MediaQueueDiagnostics> GetQueueDiagnostics()
    {
        lock (_sync)
            return (MediaQueueDiagnostics[])[.. _tracks.Select(pair => new MediaQueueDiagnostics("audio-playback", pair.Key,
                pair.Value.SamplesAvailable * 1000d / (_options.SampleRate * _options.Channels),
                _options.MaxQueueMilliseconds, OverflowCount: pair.Value.OverflowCount,
                UnderrunCount: pair.Value.UnderrunCount, DroppedSamples: pair.Value.DroppedSamples))];
    }

    public Task StartAsync(string? outputDeviceId = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        return Task.Run(() => StartCore(outputDeviceId, cancellationToken), cancellationToken);
    }

    public Task EnsureStartedAsync(string? outputDeviceId = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        return Task.Run(() => StartCore(outputDeviceId, cancellationToken, false), cancellationToken);
    }

    public Task<IReadOnlyList<CaptureSource>> GetOutputDevicesAsync(CancellationToken cancellationToken = default) =>
        Task.Run<IReadOnlyList<CaptureSource>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                ThrowIfDisposed();
                return (CaptureSource[])[.. _context.EnumerateDevices(false)
                    .Select(device => new CaptureSource(device.Id, device.Name) { IsDefault = device.IsDefault })];
            }
        }, cancellationToken);

    public ValueTask SubmitAsync(string trackId, AudioFrame frame, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trackId);
        ArgumentNullException.ThrowIfNull(frame);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDisposed();
            lock (_sync)
            {
                ThrowIfDisposed();
                if (_device is null) throw new InvalidOperationException("The playback mixer has not been started.");
                var track = GetOrCreateTrack(trackId);
                track.Enqueue(frame, _options);
            }
        }
        finally
        {
            frame.Dispose();
        }

        return ValueTask.CompletedTask;
    }

    public void SetTrackGain(string trackId, float gain)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trackId);
        if (!ParticipantPlaybackGain.IsValid(gain))
            throw new ArgumentOutOfRangeException(nameof(gain));
        ThrowIfDisposed();
        lock (_sync)
        {
            _pendingGains[trackId] = gain;
            if (_tracks.TryGetValue(trackId, out var track)) track.SetGain(_deafened ? 0 : gain);
        }
    }

    public void SetDeafened(bool deafened)
    {
        ThrowIfDisposed();
        lock (_sync)
        {
            _deafened = deafened;
            foreach (var (id, track) in _tracks)
                track.SetGain(deafened ? 0 : _pendingGains.GetValueOrDefault(id, 1f));
            foreach (var sound in _sounds.Values)
                sound.SetGain(deafened && !sound.AudibleWhenDeafened ? 0 : _soundGain);
        }
    }

    public ValueTask StopTrackAsync(string trackId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trackId);
        ThrowIfDisposed();
        MiniAudioPlaybackTrack? track;
        lock (_sync)
        {
            _pendingGains.Remove(trackId);
            _tracks.Remove(trackId, out track);
            PublishTracks();
        }

        track?.Dispose();
        return ValueTask.CompletedTask;
    }

    public void SetComfortNoiseGain(float gain) => _comfortNoise.Gain = gain;

    public void SetOutputGain(float gain)
    {
        if (!float.IsFinite(gain) || gain is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(gain));
        lock (_sync)
        {
            ThrowIfDisposed();
            _outputGain = gain;
            _outputLimiter?.Gain = gain;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        SetReferenceEnabled(false);
        MiniAudioDevice? device;
        MiniAudioPlaybackTrack[] tracks;
        lock (_sync)
        {
            StopSoundsCore();
            device = _device;
            _device = null;
            _outputLimiter = null;
            _outputDeviceId = null;
            tracks = [.. _tracks.Values];
            _tracks.Clear();
            _pendingGains.Clear();
            PublishTracks();
        }

        foreach (var track in tracks) track.Dispose();
        device?.Dispose();
        _renderReference.Writer.TryComplete();
        while (_renderReference.Reader.TryRead(out var pending)) pending.Dispose();
        _context.Dispose();
        return ValueTask.CompletedTask;
    }

    private void StartCore(string? outputDeviceId, CancellationToken cancellationToken, bool applyRoute = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            ThrowIfDisposed();
            if (_device?.IsStarted == true && !applyRoute) return;
            var resolvedId = ResolveDevice(outputDeviceId);
            if (_device is not null)
            {
                if (!_device.IsStarted || !AudioDeviceIdentity.Matches(_outputDeviceId, resolvedId))
                    SwitchOutputCore(resolvedId, cancellationToken);
                return;
            }

            var device = OpenOutput(resolvedId);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                _outputLimiter = new OutputPeakLimiter(_options.SampleRate) { Gain = _outputGain };
                device.Start();
                _device = device;
                _outputDeviceId = resolvedId;
                Interlocked.Increment(ref _outputRouteVersion);
            }
            catch
            {
                device.Dispose();
                _outputLimiter = null;
                _outputDeviceId = null;
                throw;
            }
        }
    }

    public Task SwitchOutputDeviceAsync(string? outputDeviceId, CancellationToken cancellationToken = default) =>
        StartAsync(outputDeviceId, cancellationToken);

    private void SwitchOutputCore(string resolvedId, CancellationToken cancellationToken)
    {
        var previous = _device!;
        var previousLimiter = _outputLimiter;
        var replacementLimiter = new OutputPeakLimiter(_options.SampleRate) { Gain = _outputGain };
        var replacement = OpenOutput(resolvedId);
        var stopped = false;
        var referenceReset = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            stopped = previous.IsStarted;
            Interlocked.Increment(ref _outputRouteVersion);
            previous.Stop();
            _outputLimiter = replacementLimiter;
            ResetRenderReferenceQueue();
            referenceReset = true;
            replacement.Start();
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception failure)
        {
            var failures = new List<Exception> { failure };
            try
            {
                replacement.Stop();
            }
            catch (Exception cleanupFailure)
            {
                failures.Add(cleanupFailure);
            }

            try
            {
                replacement.Dispose();
            }
            catch (Exception cleanupFailure)
            {
                failures.Add(cleanupFailure);
            }

            _outputLimiter = previousLimiter;
            if (referenceReset) ResetRenderReferenceQueue();
            if (stopped)
            {
                try
                {
                    previous.Start();
                }
                catch (Exception recoveryFailure)
                {
                    _device = null;
                    _outputDeviceId = null;
                    failures.Add(recoveryFailure);
                    try
                    {
                        previous.Dispose();
                    }
                    catch (Exception cleanupFailure)
                    {
                        failures.Add(cleanupFailure);
                    }
                }
            }

            if (failures.Count > 1) throw new AggregateException(failures);
            throw;
        }

        _device = replacement;
        _outputDeviceId = resolvedId;
        try
        {
            previous.Dispose();
        }
        catch
        {
            System.Diagnostics.Trace.WriteLine(
                "Previous audio output device cleanup failed after a successful route switch.");
        }
    }

    private MiniAudioDevice OpenOutput(string deviceId) =>
        _context.OpenDevice(false, _options.SampleRate, _options.Channels, 10, 3, deviceId, null, RenderOutput);

    private string ResolveDevice(string? deviceId)
    {
        var devices = _context.EnumerateDevices(false);
        if (string.IsNullOrWhiteSpace(deviceId) || deviceId.Equals("default", StringComparison.OrdinalIgnoreCase))
            return devices.FirstOrDefault(device => device.IsDefault)?.Id ??
                   throw new InvalidOperationException("The default output device is unavailable.");
        var selected = devices.FirstOrDefault(device => AudioDeviceIdentity.Matches(device.Id, deviceId));
        if (selected is not null) return selected.Id;

        if (AudioDeviceIdentity.Matches(_outputDeviceId, deviceId)) _outputDeviceId = null;
        throw new ArgumentException("The selected output device is unavailable.", nameof(deviceId));
    }

    private void RenderOutput(Span<float> samples)
    {
        // MiniAudioDevice clears the output buffer before invoking the mixer.
        var tracks = Volatile.Read(ref _renderTracks);
        var sounds = Volatile.Read(ref _renderSounds);
        foreach (var track in tracks) track.Render(samples);
        foreach (var sound in sounds) sound.Render(samples);
        _comfortNoise.Mix(samples, _deafened);
        _outputLimiter?.Process(samples, _options.Channels);
        if (_options.Channels == 2)
            for (var index = 0; index < samples.Length; index++)
                samples[index] *= 0.70710677f;
        CopyRenderReference(samples, _options.Channels);
    }

    public async IAsyncEnumerable<AudioFrame> ReadRenderedAudioAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (Interlocked.Exchange(ref _referenceReader, 1) != 0)
            throw new InvalidOperationException("Only one APM render-reference reader is supported.");
        try
        {
            await foreach (var frame in _renderReference.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return frame;
        }
        finally
        {
            SetReferenceEnabled(false);
            Volatile.Write(ref _referenceReader, 0);
        }
    }

    public void SetReferenceEnabled(bool enabled)
    {
        lock (_referenceSync)
        {
            ObjectDisposedException.ThrowIf(enabled && Volatile.Read(ref _disposed) != 0, this);
            if (_referenceEnabled != 0 == enabled && enabled) return;
            Volatile.Write(ref _referenceEnabled, enabled ? 1 : 0);
            Interlocked.Increment(ref _referenceGeneration);
            while (_renderReference.Reader.TryRead(out var pending)) pending.Dispose();
        }
    }

    private void CopyRenderReference(ReadOnlySpan<float> buffer, int channels)
    {
        if (Volatile.Read(ref _disposed) != 0 || buffer.IsEmpty) return;
        var sampleOffset = Interlocked.Add(ref _renderSamples, buffer.Length / channels) - buffer.Length / channels;
        var generation = Volatile.Read(ref _referenceGeneration);
        if (Volatile.Read(ref _referenceEnabled) == 0 || Volatile.Read(ref _referenceReader) == 0) return;
        var owner = MemoryPool<float>.Shared.Rent(buffer.Length);
        buffer.CopyTo(owner.Memory.Span);
        var frame = new AudioFrame(owner, buffer.Length, _options.SampleRate, channels,
            TimeSpan.FromSeconds((double)sampleOffset / _options.SampleRate));
        lock (_referenceSync)
        {
            if (generation != _referenceGeneration || _referenceEnabled == 0 ||
                Volatile.Read(ref _referenceReader) == 0 || Volatile.Read(ref _disposed) != 0)
            {
                frame.Dispose();
                return;
            }

            if (!_renderReference.Writer.TryWrite(frame)) frame.Dispose();
        }
    }

    private void ResetRenderReferenceQueue()
    {
        lock (_referenceSync)
        {
            Interlocked.Increment(ref _referenceGeneration);
            while (_renderReference.Reader.TryRead(out var pending)) pending.Dispose();
        }
    }

    private MiniAudioPlaybackTrack GetOrCreateTrack(string trackId)
    {
        if (_tracks.TryGetValue(trackId, out var existing)) return existing;
        var track = new MiniAudioPlaybackTrack(_options.SampleRate, _options.Channels, _options.MaxSamples,
            _options.AdaptiveRebuffer);
        track.SetGain(_deafened ? 0 : _pendingGains.GetValueOrDefault(trackId, 1f));
        _tracks.Add(trackId, track);
        PublishTracks();
        return track;
    }

    private void PublishTracks() => Volatile.Write(ref _renderTracks, [.. _tracks.Values]);

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed != 0, this);
}
