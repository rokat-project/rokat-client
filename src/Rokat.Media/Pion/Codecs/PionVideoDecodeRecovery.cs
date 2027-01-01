using System.Diagnostics;

namespace Rokat.Media.Pion.Codecs;

/// <summary>Waits for a complete keyframe whenever the decoder's input loses a video frame.</summary>
internal sealed class PionVideoDecodeRecovery(Func<long> readQueueDrops, Func<CancellationToken, Task> requestKeyframe)
{
    private static readonly TimeSpan RequestInterval = TimeSpan.FromMilliseconds(500);
    private long _observedDrops;
    private long? _lastRequest;
    private bool _awaitingKeyframe = true;
    private bool _started;

    public bool TryAccept(bool keyframe, out bool resetDecoder)
    {
        var drops = readQueueDrops();
        _awaitingKeyframe |= drops != _observedDrops;
        _observedDrops = drops;

        resetDecoder = false;
        if (_awaitingKeyframe && !keyframe) return false;

        resetDecoder = _awaitingKeyframe && _started;
        _awaitingKeyframe = false;
        _started = true;
        return true;
    }

    /// <summary>Invalidates decoder references even if a recent request suppresses another keyframe request.</summary>
    public Task RequestKeyframeAsync(CancellationToken cancellationToken)
    {
        _awaitingKeyframe = true;
        if (_lastRequest is { } last && Stopwatch.GetElapsedTime(last) < RequestInterval)
            return Task.CompletedTask;
        _lastRequest = Stopwatch.GetTimestamp();
        return requestKeyframe(cancellationToken);
    }
}
