using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Rokat.Media.Audio;
using Rokat.Media.Frames;
using Rokat.Media.Input;
using Rokat.Media.Native.MiniAudio;

namespace Rokat.Media.Capture;

/// <summary>Captures one microphone into a bounded queue of pooled 48 kHz mono frames.</summary>
public sealed class MiniAudioMicrophoneCapture : IMicrophoneCapture, IAudioCaptureDiagnostics,
    IMicrophoneCapturePushToTalkLatch
{
    public const string DefaultDeviceId = "default";
    private const int SampleRate = 48_000;
    private const int Channels = 1;
    private const int DefaultQueueCapacity = 8;

    private readonly Lock _sync = new();
    private readonly MiniAudioContext _context;
    private readonly int _queueCapacity;
    private CaptureSession? _session;
    private CapturePrivacy _privacy = new(0, false);
    private IPushToTalkLatch? _pushToTalkLatch;
    private AudioCaptureDiagnostics _lastDiagnostics = new(0, 0, 0, 0);
    private bool _disposed;
    private Task? _disposeTask;

    public MiniAudioMicrophoneCapture(int queueCapacity = DefaultQueueCapacity)
    {
        if (queueCapacity < 2)
            throw new ArgumentOutOfRangeException(nameof(queueCapacity), queueCapacity,
                "Queue capacity must be at least 2.");
        _queueCapacity = queueCapacity;
        _context = new MiniAudioContext();
    }

    /// <summary>Returns capture devices using IDs accepted by <see cref="CaptureAsync"/>.</summary>
    public Task<IReadOnlyList<CaptureSource>> GetSourcesAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<CaptureSource>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                ThrowIfDisposedUnsafe();
                return (CaptureSource[])[.. _context.EnumerateDevices(true)
                    .Select(device => new CaptureSource(device.Id, device.Name) { IsDefault = device.IsDefault })];
            }
        }, cancellationToken);
    }

    public async IAsyncEnumerable<AudioFrame> CaptureAsync(
        string deviceId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);

        CaptureSession session;
        lock (_sync)
        {
            ThrowIfDisposedUnsafe();
            if (_session is not null) throw new InvalidOperationException("A microphone capture is already active.");

            session = new CaptureSession(_queueCapacity, _privacy);
            try
            {
                var selectedId = ResolveDevice(deviceId);
                session.Device = OpenCapture(selectedId, session);

                session.Device.Start();
                _session = session;
            }
            catch
            {
                session.Stop();
                throw;
            }
        }

        try
        {
            while (await session.Queue.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                while (session.TryRead(out var frame))
                    yield return frame;
        }
        finally
        {
            await StopSessionAsync(session).ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (_disposeTask is not null) return new ValueTask(_disposeTask);
            _disposed = true;
            var session = _session;
            _session = null;
            _disposeTask = Task.Run(() => DisposeCoreAsync(session));
            return new ValueTask(_disposeTask);
        }
    }

    private async Task DisposeCoreAsync(CaptureSession? session)
    {
        try
        {
            if (session is not null)
            {
                await session.StopAsync().ConfigureAwait(false);
                lock (_sync) _lastDiagnostics = session.GetDiagnostics();
            }
        }
        finally
        {
            _context.Dispose();
        }
    }

    private async ValueTask StopSessionAsync(CaptureSession session)
    {
        try
        {
            await session.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_session, session))
                {
                    _lastDiagnostics = session.GetDiagnostics();
                    _session = null;
                }
            }
        }
    }

    private string? ResolveDevice(string deviceId)
    {
        if (deviceId.Equals(DefaultDeviceId, StringComparison.OrdinalIgnoreCase)) return null;
        var selected = _context.EnumerateDevices(true)
            .FirstOrDefault(device => AudioDeviceIdentity.Matches(device.Id, deviceId));
        return selected?.Id ?? throw new ArgumentException(
            $"Capture device '{deviceId}' is not available.", nameof(deviceId));
    }

    private MiniAudioDevice OpenCapture(string? deviceId, CaptureSession session) =>
        _context.OpenDevice(true, SampleRate, Channels, 10, 3, deviceId,
            samples => session.Enqueue(samples, session.Privacy,
                Volatile.Read(ref _pushToTalkLatch)?.Current), null);

    public AudioCaptureDiagnostics GetCaptureDiagnostics()
    {
        lock (_sync) return _session?.GetDiagnostics() ?? _lastDiagnostics;
    }

    public void SetPrivacyEpoch(long epoch, bool closed)
    {
        lock (_sync)
        {
            ThrowIfDisposedUnsafe();
            if (epoch < _privacy.Epoch || (epoch == _privacy.Epoch && closed == _privacy.Closed)) return;
            _privacy = new CapturePrivacy(epoch, closed);
            _session?.SetPrivacyEpoch(_privacy);
        }
    }

    public void SetPushToTalkLatch(IPushToTalkLatch latch)
    {
        ArgumentNullException.ThrowIfNull(latch);
        Volatile.Write(ref _pushToTalkLatch, latch);
    }

    private void ThrowIfDisposed()
    {
        lock (_sync) ThrowIfDisposedUnsafe();
    }

    private void ThrowIfDisposedUnsafe() => ObjectDisposedException.ThrowIf(_disposed, this);

    /// <summary>Owns the device callback and bounded frame queue for one active microphone stream.</summary>
    private sealed class CaptureSession(int queueCapacity, CapturePrivacy privacy)
    {
        private readonly MemoryPool<float> _pool = MemoryPool<float>.Shared;
        private readonly Lock _queueSync = new();
        private long _sampleCount;
        private long _capturedFrames;
        private long _droppedFrames;
        private long _queuedSamples;
        private long _lastCallbackTimestamp;
        private long _lastCallbackExpectedTicks;
        private long _callbackIntervals;
        private long _lateCallbackIntervals;
        private long _maximumCallbackIntervalTicks;
        private long _maximumCallbackLatenessTicks;
        private int _stopped;
        private readonly TaskCompletionSource _stopCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CapturePrivacy _privacy = privacy;
        private readonly long _maximumQueuedSamples = checked((long)queueCapacity * SampleRate / 100);

        public Channel<QueuedCaptureFrame> Queue { get; } =
            Channel.CreateBounded<QueuedCaptureFrame>(new BoundedChannelOptions(queueCapacity)
            {
                SingleReader = false,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false
            });
        public MiniAudioDevice? Device { get; set; }
        public CapturePrivacy Privacy => Volatile.Read(ref _privacy);

        public void Enqueue(ReadOnlySpan<float> samples, CapturePrivacy privacy,
            PushToTalkLatchSnapshot? pttSnapshot)
        {
            if (samples.IsEmpty || Volatile.Read(ref _stopped) != 0) return;
            ObserveCallbackCadence(samples.Length);
            var owner = _pool.Rent(samples.Length);
            if (privacy.Closed) owner.Memory.Span[..samples.Length].Clear();
            else samples.CopyTo(owner.Memory.Span);
            var start = Interlocked.Add(ref _sampleCount, samples.Length) - samples.Length;
            var frame = new AudioFrame(owner, samples.Length, SampleRate, Channels,
                TimeSpan.FromSeconds(start / (double)SampleRate), privacy.Epoch)
            {
                CaptureTransmitPermitRevision = pttSnapshot?.Revision,
                CaptureTransmitPermitBindingRevision = pttSnapshot?.BindingRevision
            };
            Interlocked.Increment(ref _capturedFrames);
            lock (_queueSync)
            {
                if (!ReferenceEquals(privacy, _privacy))
                {
                    frame.Samples.Span.Clear();
                    frame.Dispose();
                    return;
                }

                if (Volatile.Read(ref _stopped) != 0 || samples.Length > _maximumQueuedSamples)
                {
                    if (_stopped == 0) Interlocked.Increment(ref _droppedFrames);
                    frame.Dispose();
                    return;
                }

                while (_queuedSamples + samples.Length > _maximumQueuedSamples ||
                       Queue.Reader.Count >= queueCapacity)
                {
                    if (!Queue.Reader.TryRead(out var stale)) break;
                    _queuedSamples -= stale.Frame.Samples.Length;
                    Interlocked.Increment(ref _droppedFrames);
                    stale.Frame.Dispose();
                }

                if (Queue.Writer.TryWrite(new QueuedCaptureFrame(frame, Stopwatch.GetTimestamp())))
                    _queuedSamples += samples.Length;
                else
                {
                    if (_stopped == 0) Interlocked.Increment(ref _droppedFrames);
                    frame.Dispose();
                }
            }
        }

        public bool TryRead(out AudioFrame frame)
        {
            lock (_queueSync)
            {
                if (!Queue.Reader.TryRead(out var entry))
                {
                    frame = null!;
                    return false;
                }

                frame = entry.Frame;
                _queuedSamples -= frame.Samples.Length;
                return true;
            }
        }

        public void SetPrivacyEpoch(CapturePrivacy privacy)
        {
            lock (_queueSync)
            {
                Volatile.Write(ref _privacy, privacy);
                while (Queue.Reader.TryRead(out var pending))
                {
                    _queuedSamples -= pending.Frame.Samples.Length;
                    pending.Frame.Samples.Span.Clear();
                    pending.Frame.Dispose();
                }
            }
        }

        public AudioCaptureDiagnostics GetDiagnostics()
        {
            var last = Interlocked.Read(ref _lastCallbackTimestamp);
            double? age = Volatile.Read(ref _stopped) == 0 && last != 0
                ? Stopwatch.GetElapsedTime(last).TotalMilliseconds
                : null;
            return new AudioCaptureDiagnostics(Interlocked.Read(ref _capturedFrames),
                Interlocked.Read(ref _droppedFrames),
                Math.Max(0, Interlocked.Read(ref _queuedSamples)) * 1_000d / SampleRate,
                Queue.Reader.TryPeek(out var oldest)
                    ? Stopwatch.GetElapsedTime(oldest.EnqueuedAt).TotalMilliseconds
                    : 0,
                Interlocked.Read(ref _callbackIntervals), Interlocked.Read(ref _lateCallbackIntervals),
                ToMilliseconds(Interlocked.Read(ref _maximumCallbackIntervalTicks)),
                ToMilliseconds(Interlocked.Read(ref _maximumCallbackLatenessTicks)), age);
        }

        private void ObserveCallbackCadence(int sampleCount)
        {
            var timestamp = Stopwatch.GetTimestamp();
            var previous = Interlocked.Exchange(ref _lastCallbackTimestamp, timestamp);
            if (previous != 0)
            {
                var interval = timestamp - previous;
                var late = Math.Max(0, interval - Interlocked.Read(ref _lastCallbackExpectedTicks));
                Interlocked.Increment(ref _callbackIntervals);
                if (late > Stopwatch.Frequency / 100) Interlocked.Increment(ref _lateCallbackIntervals);
                UpdateMaximum(ref _maximumCallbackIntervalTicks, interval);
                UpdateMaximum(ref _maximumCallbackLatenessTicks, late);
            }

            Interlocked.Exchange(ref _lastCallbackExpectedTicks, sampleCount * Stopwatch.Frequency / SampleRate);
        }

        private static double ToMilliseconds(long ticks) => ticks * 1_000d / Stopwatch.Frequency;

        private static void UpdateMaximum(ref long maximum, long value)
        {
            var current = Interlocked.Read(ref maximum);
            while (value > current)
            {
                var observed = Interlocked.CompareExchange(ref maximum, value, current);
                if (observed == current) return;
                current = observed;
            }
        }

        public void Stop() => StopAsync().AsTask().GetAwaiter().GetResult();

        public ValueTask StopAsync()
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0) return new ValueTask(_stopCompletion.Task);
            try
            {
                StopCore();
                _stopCompletion.TrySetResult();
            }
            catch (Exception exception)
            {
                _stopCompletion.TrySetException(exception);
            }

            return new ValueTask(_stopCompletion.Task);
        }

        private void StopCore()
        {
            try
            {
                var device = Device;
                if (device is null) return;
                Device = null;
                try
                {
                    device.Stop();
                }
                finally
                {
                    device.Dispose();
                }
            }
            finally
            {
                Queue.Writer.TryComplete();
                while (TryRead(out var frame)) frame.Dispose();
            }
        }

        public readonly record struct QueuedCaptureFrame(AudioFrame Frame, long EnqueuedAt);
    }

    private sealed record CapturePrivacy(long Epoch, bool Closed);
}
