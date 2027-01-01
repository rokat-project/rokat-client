using System.Diagnostics;
using Rokat.Media.Pion.Codecs;

namespace Rokat.Media.Pion.Diagnostics;

/// <summary>Measures encoded screen traffic and native codec work across successive bridge statistics samples.</summary>
internal sealed class PionScreenMeasurements(MediaVideoFormat format)
{
    private long _encodedBytes;
    private long _encodedFrames;
    private long _processedFrames;
    private long _processingTicks;
    private long _cadenceSkips;
    private long _staticSkips;
    private long _encoderSkips;
    private long _decodeRecoverySkips;
    private readonly Lock _bridgeTimingSync = new();
    private BridgeTimingSample _bridgeTiming;
    private readonly BridgeTimingSample[] _bridgeTimingWindow = new BridgeTimingSample[3];
    private int _bridgeTimingWindowCount;
    private int _bridgeTimingWindowNext;
    private int _targetFps;
    private EncoderConfiguration? _encoderConfiguration;
    private string _encoderImplementation = "unknown";
    private int _uncappedMotionKbps;
    private long _lastMotionAt;
    private int _receiverReferenceKbps;
    private Sample? _previous;
    private PionScreenFeedback? _feedback;

    private MediaVideoFormat _format = format;
    private readonly (int Width, int Height) _profileSize = (format.Width, format.Height);
    public MediaVideoFormat Format => Volatile.Read(ref _format);
    public int ReceiverReferenceKbps => Volatile.Read(ref _receiverReferenceKbps);
    public PionScreenFeedback? Feedback => Volatile.Read(ref _feedback);
    public void RecordFeedback(PionScreenFeedback feedback) => Volatile.Write(ref _feedback, feedback);

    public void ObserveReceiverCap(PionScreenSample sample, int previousCap, int cap, long now, bool room)
    {
        var current = Format;
        var configured = current.TargetBitrateKbps.GetValueOrDefault();
        if (configured == 0) return;
        var active = Volatile.Read(ref _encoderConfiguration)?.BitrateKbps ?? 0;
        var atFullProfile = (current.Width, current.Height) == _profileSize &&
                            (room ? PionScreenNetworkAdaptation.FitsRoomBudget(configured, active) : active == configured);
        if (atFullProfile && (previousCap <= 0 || previousCap >= configured) &&
            sample.BitrateKbps is > 0 &&
            sample.EncodedFramesPerSecond >= Math.Max(6, Format.FramesPerSecond.GetValueOrDefault() * 0.7))
        {
            _uncappedMotionKbps = Math.Clamp((int)Math.Ceiling(sample.BitrateKbps.Value), 1, configured);
            _lastMotionAt = now;
        }

        // Freeze the actual cost of motion for the duration of this limit. A clean
        // low-complexity scene can use a fraction of the configured encoder ceiling.
        if (cap <= 0 || cap >= configured) Volatile.Write(ref _receiverReferenceKbps, 0);
        else if (_receiverReferenceKbps == 0 && _lastMotionAt != 0 &&
                 Stopwatch.GetElapsedTime(_lastMotionAt, now) < TimeSpan.FromSeconds(5))
            Volatile.Write(ref _receiverReferenceKbps, _uncappedMotionKbps);
    }

    public void RecordResolution(int width, int height)
    {
        var current = Format;
        if (current.Width != width || current.Height != height)
            Volatile.Write(ref _format, current with { Width = width, Height = height });
    }

    public string EncoderImplementation => Volatile.Read(ref _encoderImplementation);

    public void RecordEncoder(string implementation) => Volatile.Write(ref _encoderImplementation, implementation);

    public void RecordTargetFps(int fps) => Volatile.Write(ref _targetFps, fps);

    public void RecordEncoderConfiguration(int bitrateKbps, bool created)
    {
        var prior = _encoderConfiguration;
        Volatile.Write(ref _encoderConfiguration, new EncoderConfiguration(bitrateKbps,
            (prior?.Creates ?? 0) + (created ? 1 : 0), (prior?.RateUpdates ?? 0) + (created ? 0 : 1)));
    }

    public void RecordCadenceSkip() => Interlocked.Increment(ref _cadenceSkips);

    public void RecordStaticSkip() => Interlocked.Increment(ref _staticSkips);

    public void RecordEncoderSkip() => Interlocked.Increment(ref _encoderSkips);

    public void RecordDecodeRecoverySkip() => Interlocked.Increment(ref _decodeRecoverySkips);

    public long DecodeRecoverySkips => Interlocked.Read(ref _decodeRecoverySkips);

    public MediaScreenEncoderDiagnostics GetEncoderDiagnostics(bool requested)
    {
        var configuration = Volatile.Read(ref _encoderConfiguration);
        var current = Format;
        var motion = ReceiverReferenceKbps;
        var bridge = TakeBridgeDiagnostics();
        return new MediaScreenEncoderDiagnostics(current.FramesPerSecond, current.TargetBitrateKbps, requested,
            configuration is null ? null : Volatile.Read(ref _targetFps), configuration?.BitrateKbps,
            configuration?.Creates ?? 0, configuration?.RateUpdates ?? 0, Interlocked.Read(ref _cadenceSkips),
            Interlocked.Read(ref _staticSkips), Interlocked.Read(ref _encoderSkips), motion > 0 ? motion : null,
            bridge);
    }

    public void RecordBridgeSend(PionScreenBridgeSendTiming timing)
    {
        lock (_bridgeTimingSync)
        {
            _bridgeTiming = _bridgeTiming.Add(new BridgeTimingSample(1, timing.ManagedWriteTicks,
                timing.ManagedWriteTicks, timing.AcknowledgementWaitTicks, timing.AcknowledgementWaitTicks));
        }
    }

    private MediaScreenBridgeDiagnostics TakeBridgeDiagnostics()
    {
        BridgeTimingSample aggregate = default;
        int windowCount;
        lock (_bridgeTimingSync)
        {
            _bridgeTimingWindow[_bridgeTimingWindowNext] = _bridgeTiming;
            _bridgeTiming = default;
            _bridgeTimingWindowNext = (_bridgeTimingWindowNext + 1) % _bridgeTimingWindow.Length;
            _bridgeTimingWindowCount = Math.Min(_bridgeTimingWindowCount + 1, _bridgeTimingWindow.Length);
            for (var i = 0; i < _bridgeTimingWindowCount; i++)
                aggregate = aggregate.Add(_bridgeTimingWindow[i]);
            windowCount = _bridgeTimingWindowCount;
        }

        return new MediaScreenBridgeDiagnostics(windowCount, aggregate.Count,
            AverageMilliseconds(aggregate.WriteTicks, aggregate.Count), ToMilliseconds(aggregate.WriteMaximumTicks),
            aggregate.Count, AverageMilliseconds(aggregate.DequeuedAckTicks, aggregate.Count),
            ToMilliseconds(aggregate.DequeuedAckMaximumTicks));
    }

    private static double? AverageMilliseconds(long ticks, long count) =>
        count == 0 ? null : ToMilliseconds(ticks) / count;

    private static double? ToMilliseconds(long ticks) =>
        ticks == 0 ? null : ticks * 1000d / Stopwatch.Frequency;

    /// <summary>Combines screen bridge timing totals and peaks across diagnostic samples.</summary>
    private readonly record struct BridgeTimingSample(
        long Count,
        long WriteTicks,
        long WriteMaximumTicks,
        long DequeuedAckTicks,
        long DequeuedAckMaximumTicks)
    {
        public BridgeTimingSample Add(BridgeTimingSample other) => new(
            Count + other.Count, WriteTicks + other.WriteTicks, Math.Max(WriteMaximumTicks, other.WriteMaximumTicks),
            DequeuedAckTicks + other.DequeuedAckTicks, Math.Max(DequeuedAckMaximumTicks, other.DequeuedAckMaximumTicks));
    }

    public void RecordEncodedFrame(int bytes)
    {
        Interlocked.Add(ref _encodedBytes, bytes);
        Interlocked.Increment(ref _encodedFrames);
    }

    public uint RecordProcessedFrame(long started)
    {
        var completed = Stopwatch.GetTimestamp();
        Interlocked.Add(ref _processingTicks, completed - started);
        Interlocked.Increment(ref _processedFrames);
        return (uint)Math.Min(Stopwatch.GetElapsedTime(started, completed).TotalMicroseconds, uint.MaxValue);
    }

    public PionScreenSample TakeSample(long timestamp)
    {
        var current = new Sample(timestamp, Interlocked.Read(ref _encodedBytes), Interlocked.Read(ref _encodedFrames),
            Interlocked.Read(ref _processedFrames), Interlocked.Read(ref _processingTicks));
        var previous = _previous;
        _previous = current;
        if (previous is not { } prior || prior.Timestamp >= timestamp)
            return new PionScreenSample(null, null, null, current.ProcessedFrames, null);

        var seconds = Stopwatch.GetElapsedTime(prior.Timestamp, timestamp).TotalSeconds;
        var processedFrames = current.ProcessedFrames - prior.ProcessedFrames;
        return new PionScreenSample((current.EncodedFrames - prior.EncodedFrames) / seconds,
            (current.EncodedBytes - prior.EncodedBytes) * 8d / (1000 * seconds), processedFrames / seconds,
            current.ProcessedFrames, processedFrames == 0
                ? null
                : (current.ProcessingTicks - prior.ProcessingTicks) * 1000d /
                  (Stopwatch.Frequency * (double)processedFrames));
    }

    private readonly record struct Sample(
        long Timestamp,
        long EncodedBytes,
        long EncodedFrames,
        long ProcessedFrames,
        long ProcessingTicks);

    private sealed record EncoderConfiguration(int BitrateKbps, long Creates, long RateUpdates);
}

internal readonly record struct PionScreenSample(
    double? EncodedFramesPerSecond,
    double? BitrateKbps,
    double? ProcessedFramesPerSecond,
    long ProcessedFrames,
    double? AverageProcessingMilliseconds);

internal readonly record struct PionScreenBridgeSendTiming(
    long ManagedWriteTicks,
    long AcknowledgementWaitTicks);
