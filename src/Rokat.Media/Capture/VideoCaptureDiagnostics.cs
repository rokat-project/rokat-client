using Rokat.Media.Frames;

namespace Rokat.Media.Capture;

/// <summary>Aggregates frame counters without performing work on capture callbacks.</summary>
internal sealed class VideoCaptureDiagnostics(int queueCapacity)
{
    private long _framesProduced;
    private long _framesDelivered;
    private long _framesDropped;
    private long _framesRejected;
    private long _bytesProduced;
    private long _formatChanges;
    private long _sourceStops;
    private long _errors;
    private int _queueDepth;
    private int _maximumQueueDepth;
    private long _lastFrameTimestampTicks = -1;

    public VideoCaptureDiagnosticsSnapshot Snapshot => new(
        Interlocked.Read(ref _framesProduced), Interlocked.Read(ref _framesDelivered),
        Interlocked.Read(ref _framesDropped), Interlocked.Read(ref _framesRejected),
        Interlocked.Read(ref _bytesProduced), Interlocked.Read(ref _formatChanges),
        Interlocked.Read(ref _sourceStops), Interlocked.Read(ref _errors),
        Volatile.Read(ref _queueDepth), queueCapacity,
        Interlocked.Read(ref _lastFrameTimestampTicks) < 0
            ? null
            : new TimeSpan(Interlocked.Read(ref _lastFrameTimestampTicks)),
        Volatile.Read(ref _maximumQueueDepth));

    public void Produced(VideoFrame frame)
    {
        Interlocked.Increment(ref _framesProduced);
        Interlocked.Add(ref _bytesProduced, frame.Pixels.Length);
        Interlocked.Exchange(ref _lastFrameTimestampTicks, frame.Timestamp.Ticks);
    }

    public void Queued()
    {
        var depth = Interlocked.Increment(ref _queueDepth);
        var previous = Volatile.Read(ref _maximumQueueDepth);
        while (depth > previous)
        {
            var observed = Interlocked.CompareExchange(ref _maximumQueueDepth, depth, previous);
            if (observed == previous) break;
            previous = observed;
        }
    }

    public void Delivered()
    {
        Interlocked.Increment(ref _framesDelivered);
        Interlocked.Decrement(ref _queueDepth);
    }

    public void Dropped(bool queued)
    {
        Interlocked.Increment(ref _framesDropped);
        if (queued) Interlocked.Decrement(ref _queueDepth);
    }

    public void Rejected()
    {
        Interlocked.Increment(ref _framesRejected);
    }

    public void FormatChanged()
    {
        Interlocked.Increment(ref _formatChanges);
    }

    public void Stopped(Exception? error)
    {
        Interlocked.Increment(ref _sourceStops);
        if (error is not null) Interlocked.Increment(ref _errors);
    }
}
