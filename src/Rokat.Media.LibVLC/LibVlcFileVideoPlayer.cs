using System.Diagnostics;
using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
using Rokat.Media.Audio;
using Rokat.Media.Diagnostics;
using Rokat.Media.Playback;

namespace Rokat.Media.LibVLC;

/// <summary>Decodes seekable file input into bounded BGRA frames on LibVLC threads without native UI windows.</summary>
public sealed class LibVlcFileVideoPlayer : IAsyncDisposable
{
    private readonly SemaphoreSlim _commands = new(1, 1);
    private readonly SemaphoreSlim _pollWake = new(0, 1);
    private readonly Lock _lifecycle = new();
    private readonly object _frames = new();
    private readonly CancellationTokenSource _lifetime = new();
    private LibVLCSharp.Shared.LibVLC? _engine;
    private MediaPlayer? _player;
    private LibVLCSharp.Shared.Media? _media;
    private LibVlcFileMediaInput? _input;
    private Stream? _source;
    private Task? _poll;
    private IntPtr _pixels;
    private IntPtr _decoded;
    private int _width, _height, _pitch;
    private long _frameRevision;
    private long _sampledAt, _sampledFrameRevision;
    private long? _seekTarget;
    private long _seekStarted;
    private long _seekOrigin;
    private FileVideoState _state = FileVideoState.Empty;
    private FileVideoFrame _frame = FileVideoFrame.Empty;
    private int _disposed;
    private Exception? _callbackFailure;
    private int _specificFailureReported;
    private string? _outputDeviceId;
    private float _playbackRate = 1;

    public FileVideoState State => Volatile.Read(ref _state);
    public FileVideoFrame Frame => Volatile.Read(ref _frame);

    public async Task StartAsync(Stream source, int volume, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_source is not null) throw new InvalidOperationException("The player has already started.");
            _source = source;
        }

        await _commands.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                if (_engine is not null) throw new InvalidOperationException("The player has already started.");
                LibVlcRuntime.Initialize();
                // Memory video callbacks require CPU decoding. With multiple decoder threads,
                // VLC 3 can present frames from the wrong part of an H.264 file after a paused seek.
                _engine = new LibVLCSharp.Shared.LibVLC("--no-video-title-show", "--no-osd", "--avcodec-hw=none",
                    "--avcodec-threads=1", "--quiet");
                _input = new LibVlcFileMediaInput(source);
                _media = new LibVLCSharp.Shared.Media(_engine, _input);
                _media.AddOption(":input-repeat=0");
                _player = new MediaPlayer(_engine);
                if (AudioDeviceIdentity.TryGetWasapiEndpointId(_outputDeviceId, out _))
                    _player.SetAudioOutput("mmdevice");
                ApplyOutputDevice(_player);
                _player.SetVideoFormatCallbacks(Format, null);
                _player.SetVideoCallbacks(Lock, Unlock, Display);
                _player.Volume = Math.Clamp(volume, 0, 100);
                cancellationToken.ThrowIfCancellationRequested();
                if (!_player.Play(_media)) throw new InvalidDataException("The video could not be opened.");
                _player.SetRate(_playbackRate);
            }, cancellationToken).ConfigureAwait(false);
            _poll = PollAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            ClientFailureDiagnostics.Record(exception, "LibVLC.Start", ClientFailureLevel.Error,
                stage: "InitializeAndPlay");
            throw;
        }
        finally
        {
            _commands.Release();
        }
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        try
        {
            while (true)
            {
                await Task.Delay(150, linked.Token).ConfigureAwait(false);
                var ended = false;
                await _commands.WaitAsync(linked.Token).ConfigureAwait(false);
                try
                {
                    if (_player is not { } player) return;
                    if (Interlocked.Exchange(ref _callbackFailure, null) is { } callbackFailure)
                    {
                        Interlocked.Exchange(ref _specificFailureReported, 1);
                        ClientFailureDiagnostics.Record(callbackFailure, "LibVLC.VideoFormat",
                            ClientFailureLevel.Error, stage: "NativeFormatCallback");
                    }
                    if (_input is { HasFailed: true })
                    {
                        if (_input.Failure is { } inputFailure)
                        {
                            Interlocked.Exchange(ref _specificFailureReported, 1);
                            ClientFailureDiagnostics.Record(inputFailure, "LibVLC.FileInput", ClientFailureLevel.Error,
                                stage: "OpenReadOrSeek");
                        }
                        Volatile.Write(ref _state, State with
                        {
                            IsPlaying = false,
                            CanSeek = false,
                            Ended = false,
                            Failed = true,
                            IsBuffering = false
                        });
                        // Stop outside the native input callback, which the decoder
                        // must be able to leave before Stop can join its threads.
                        await Task.Run(player.Stop, CancellationToken.None).ConfigureAwait(false);
                        return;
                    }

                    PublishPlaybackState(player);
                    ended = State.Ended && _seekTarget is null;
                }
                finally
                {
                    _commands.Release();
                }
                // A completed file has no changing clock or frames. A seek can wake the monitor.
                if (ended) await _pollWake.WaitAsync(linked.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Volatile.Write(ref _state, State with { Failed = true });
            ClientFailureDiagnostics.Record(exception, "LibVLC.PlaybackMonitor", ClientFailureLevel.Error,
                stage: "Poll");
        }
    }

    private void PublishPlaybackState(MediaPlayer player)
    {
        var previous = State;
        var nativeState = player.State;
        if (nativeState == VLCState.Error && !previous.Failed &&
            Volatile.Read(ref _specificFailureReported) == 0)
            ClientFailureDiagnostics.Record(new InvalidDataException("LibVLC reported a playback error."),
                "LibVLC.Playback", stage: "NativeErrorState");
        var playing = player.IsPlaying;
        var buffering = nativeState == VLCState.Buffering;
        var ended = nativeState == VLCState.Ended;
        var length = player.Length;
        if (length <= 0) length = previous.Length;
        var nativeTime = Math.Max(0, player.Time);
        var time = nativeTime;
        var sampledAt = Stopwatch.GetTimestamp();
        var seeking = _seekTarget is not null;
        if (_seekTarget is { } target && nativeState != VLCState.Error)
        {
            // A slow range read can outlive the optimistic time display. In that case show native
            // samples without a monotonic floor until the requested timeline has been observed.
            var movedTowardTarget = target < _seekOrigin ? nativeTime < _seekOrigin : nativeTime > _seekOrigin;
            if (nativeTime != target && (!movedTowardTarget || Math.Abs(nativeTime - target) >= 750) && !ended)
            {
                if (Stopwatch.GetElapsedTime(_seekStarted, sampledAt) < TimeSpan.FromSeconds(3)) return;
            }
            else _seekTarget = null;
        }
        if (seeking)
        {
            if (nativeState == VLCState.Error) _seekTarget = null;
            _sampledAt = 0;
        }
        var frameRevision = Volatile.Read(ref _frameRevision);
        var newFrame = frameRevision != _sampledFrameRevision;
        var advancing = playing && previous.IsPlaying && !buffering && !previous.IsBuffering;
        if (ended && length > 0)
        {
            time = length;
        }
        else if (frameRevision > 0 && !seeking)
        {
            time = Math.Max(time, previous.Time);
            // VLC 3 can stop advancing the input clock while the video output still presents frames.
            // Follow elapsed playback in that interval, bounded by frame delivery and the file duration.
            if (advancing && newFrame && _sampledAt != 0 && nativeTime <= previous.Time)
            {
                var elapsed = Stopwatch.GetElapsedTime(_sampledAt, sampledAt).TotalMilliseconds;
                time = Math.Max(time, previous.Time + (long)(elapsed * _playbackRate));
            }
        }

        if (!advancing || newFrame || nativeTime > previous.Time || _sampledAt == 0) _sampledAt = sampledAt;
        _sampledFrameRevision = frameRevision;
        if (length > 0) time = Math.Min(time, length);
        Volatile.Write(ref _state, new FileVideoState(time, length, playing, player.IsSeekable, ended,
            nativeState == VLCState.Error, buffering));
    }

    public Task SetPausedAsync(bool paused)
    {
        return CommandAsync(player => player.SetPause(paused), "Pause");
    }

    public Task SeekAsync(long milliseconds)
    {
        return CommandAsync(player =>
        {
            var length = player.Length;
            if (!player.IsSeekable || length <= 0) return;
            var target = Math.Clamp(milliseconds, 0, length);
            _seekOrigin = Math.Max(0, player.Time);
            player.Time = target;
            // Start a new timeline at the seek target. The old input clock may resume reporting stale time.
            _sampledAt = 0;
            _seekTarget = target;
            _seekStarted = Stopwatch.GetTimestamp();
            Volatile.Write(ref _state, State with { Time = target });
            if (_pollWake.CurrentCount == 0) _pollWake.Release();
        }, "Seek");
    }

    public Task SetVolumeAsync(int volume)
    {
        return CommandAsync(player => player.Volume = Math.Clamp(volume, 0, 100), "Volume");
    }

    public Task SetPlaybackRateAsync(float rate)
    {
        if (rate is not (1f or 1.5f or 2f)) throw new ArgumentOutOfRangeException(nameof(rate));
        _playbackRate = rate;
        return CommandAsync(player => player.SetRate(rate), "PlaybackRate");
    }

    public Task SetOutputDeviceAsync(string? deviceId)
    {
        _outputDeviceId = deviceId;
        return CommandAsync(ApplyOutputDevice, "OutputDevice");
    }

    private void ApplyOutputDevice(MediaPlayer player)
    {
        if (string.IsNullOrEmpty(_outputDeviceId) || _outputDeviceId == "default")
        {
            // LibVLC accepts a null ID to restore its default endpoint; the managed annotation is stricter.
            player.SetOutputDevice(null!);
            return;
        }

        // Both MiniAudio/WASAPI and VLC/mmdevice use the persistent IMMDevice endpoint ID.
        if (AudioDeviceIdentity.TryGetWasapiEndpointId(_outputDeviceId, out var endpoint))
        {
            player.SetOutputDevice(endpoint!, "mmdevice");
            player.SetOutputDevice(endpoint!);
            return;
        }

        var device = player.AudioOutputDeviceEnum.FirstOrDefault(item =>
            string.Equals(item.DeviceIdentifier, _outputDeviceId, StringComparison.Ordinal));
        if (!string.IsNullOrEmpty(device.DeviceIdentifier)) player.SetOutputDevice(device.DeviceIdentifier);
    }

    private async Task CommandAsync(Action<MediaPlayer> command, string stage)
    {
        if (_disposed != 0) return;
        try
        {
            await _commands.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            try
            {
                if (_disposed == 0 && _input is not { HasFailed: true } && _player is { } player)
                    await Task.Run(() => command(player), _lifetime.Token).ConfigureAwait(false);
            }
            finally
            {
                _commands.Release();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ClientFailureDiagnostics.Record(exception, "LibVLC.Command",
                stage: stage);
            throw;
        }
    }

    private unsafe uint Format(ref IntPtr opaque, IntPtr chroma, ref uint width, ref uint height,
        ref uint pitches, ref uint lines)
    {
        try
        {
            if (width == 0 || height == 0) return 0;
            var scale = Math.Min(1d, Math.Min(1280d / width, 720d / height));
            width = (uint)Math.Max(1, Math.Round(width * scale));
            height = (uint)Math.Max(1, Math.Round(height * scale));
            pitches = (width * 4 + 31) & ~31u;
            lines = height;
            var pixels = (IntPtr)NativeMemory.AlignedAlloc(pitches * height, 32);
            if (pixels == IntPtr.Zero) return 0;
            var decoded = IntPtr.Zero;
            try
            {
                decoded = (IntPtr)NativeMemory.AlignedAlloc(pitches * height, 32);
                if (decoded == IntPtr.Zero) return 0;

                lock (_frames)
                {
                    if (_pixels != IntPtr.Zero) NativeMemory.AlignedFree((void*)_pixels);
                    if (_decoded != IntPtr.Zero) NativeMemory.AlignedFree((void*)_decoded);
                    _pixels = pixels;
                    _decoded = decoded;
                    pixels = decoded = IntPtr.Zero;
                    _width = (int)width;
                    _height = (int)height;
                    _pitch = (int)pitches;
                    Volatile.Write(ref _frame, FileVideoFrame.Empty);
                }
            }
            finally
            {
                // AlignedAlloc throws on failure. Until both buffers belong to the player,
                // every unsuccessful exit must release the native memory already allocated.
                if (pixels != IntPtr.Zero) NativeMemory.AlignedFree((void*)pixels);
                if (decoded != IntPtr.Zero) NativeMemory.AlignedFree((void*)decoded);
            }

            Marshal.Copy([.. "RV32"u8], 0, chroma, 4);
            return 1;
        }
        // Exceptions must never unwind through LibVLC's C callbacks.
        catch (Exception exception)
        {
            Interlocked.CompareExchange(ref _callbackFailure, exception, null);
            return 0;
        }
    }

    private IntPtr Lock(IntPtr opaque, IntPtr planes)
    {
        Monitor.Enter(_frames);
        Marshal.WriteIntPtr(planes, _decoded);
        return IntPtr.Zero;
    }

    private void Unlock(IntPtr opaque, IntPtr picture, IntPtr planes)
    {
        Monitor.Exit(_frames);
    }

    private unsafe void Display(IntPtr opaque, IntPtr picture)
    {
        lock (_frames)
        {
            // Publish at the video presentation time, rather than showing pictures ahead of their audio clock.
            if (_pixels == IntPtr.Zero || _decoded == IntPtr.Zero) return;
            Buffer.MemoryCopy((void*)_decoded, (void*)_pixels, _pitch * _height, _pitch * _height);
            Volatile.Write(ref _frame, new FileVideoFrame(_width, _height, ++_frameRevision));
        }
    }

    public unsafe bool CopyFrame(FileVideoFrame expected, IntPtr destination, int rowBytes)
    {
        lock (_frames)
        {
            if (_pixels == IntPtr.Zero || expected != _frame || expected.Width == 0 || rowBytes < _width * 4)
                return false;
            for (var row = 0; row < _height; row++)
                Buffer.MemoryCopy((byte*)_pixels + row * _pitch, (byte*)destination + row * rowBytes, rowBytes,
                    _width * 4);
            return true;
        }
    }

    public async ValueTask DisposeAsync()
    {
        Stream? source;
        lock (_lifecycle)
        {
            if (_disposed != 0) return;
            Volatile.Write(ref _disposed, 1);
            source = _source;
        }

        await _lifetime.CancelAsync();
        List<Exception> failures = [];
        try
        {
            // Close pending range reads before native Stop waits for decoder threads.
            try
            {
                await Task.Run(() => source?.Dispose()).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                failures.Add(error);
            }

            if (_poll is not null) await _poll.ConfigureAwait(false);
            await _commands.WaitAsync().ConfigureAwait(false);
            try
            {
                await Task.Run(() => DisposeNativeResources(failures)).ConfigureAwait(false);
            }
            finally
            {
                _commands.Release();
            }
        }
        finally
        {
            _lifetime.Dispose();
        }

        if (failures.Count > 0) throw new AggregateException(failures);
    }

    private void DisposeNativeResources(List<Exception> failures)
    {
        try
        {
            _player?.Stop();
        }
        catch (Exception error)
        {
            failures.Add(error);
        }

        try
        {
            foreach (var resource in new IDisposable?[] { _player, _media, _input, _engine })
                try
                {
                    resource?.Dispose();
                }
                catch (Exception error)
                {
                    failures.Add(error);
                }
        }
        finally
        {
            _player = null;
            _media = null;
            _input = null;
            _engine = null;
            ReleasePixels();
        }
    }

    private unsafe void ReleasePixels()
    {
        lock (_frames)
        {
            if (_pixels != IntPtr.Zero) NativeMemory.AlignedFree((void*)_pixels);
            if (_decoded != IntPtr.Zero) NativeMemory.AlignedFree((void*)_decoded);
            _pixels = IntPtr.Zero;
            _decoded = IntPtr.Zero;
            Volatile.Write(ref _frame, FileVideoFrame.Empty);
        }
    }
}
