using System.Diagnostics;

namespace Rokat.Platform.Windows.Video;

public readonly record struct WindowsScreenCaptureTimingSample(
    double WindowMs, int TargetFps, int FrameArrivals, int FreshFrames, int CachedFrames, int SupersededSurfaces,
    long MissedDeadlines, long MissedBeforeReadback, long MissedAfterDelay, double MaxWakeLateMs,
    double AverageReadbackMs, double MaxReadbackMs, double MaxMapMs, double MaxPixelCopyMs,
    int ReadbackBusy, int ReadbackQueueDrops, double MaxStagingAgeMs);

/// <summary>Collects WGC timing on the capture worker and counts notifications from the frame pool.</summary>
internal sealed class WindowsScreenCaptureTiming
{
    private static readonly TimeSpan SampleInterval = TimeSpan.FromSeconds(2);
    private TimeSpan _windowStart;
    private int _frameArrivals;
    private int _freshFrames;
    private int _cachedFrames;
    private int _supersededSurfaces;
    private long _missedDeadlines;
    private long _missedBeforeReadback;
    private long _missedAfterDelay;
    private double _maxWakeLateMs;
    private long _readbackTicks;
    private long _maxReadbackTicks;
    private long _maxMapTicks;
    private long _maxPixelCopyTicks;
    private int _readbackBusy;
    private int _readbackQueueDrops;
    private long _maxStagingAgeTicks;

    public void FrameArrived() => Interlocked.Increment(ref _frameArrivals);

    public void SupersededSurface() => _supersededSurfaces++;

    public void RecordWake(TimeSpan late) => _maxWakeLateMs = Math.Max(_maxWakeLateMs, late.TotalMilliseconds);

    public void MissDeadlines(long count, long beforeReadback, bool waitedForDeadline)
    {
        _missedDeadlines += count;
        _missedBeforeReadback += beforeReadback;
        if (waitedForDeadline) _missedAfterDelay += beforeReadback;
    }

    public void CachedFrame() => _cachedFrames++;

    public void ReadbackBusy() => _readbackBusy++;

    public void ReadbackQueueDrop() => _readbackQueueDrops++;

    public void FreshFrame(long submitTicks, long submittedAt, long mapStarted, long mapped, long copied, long finished)
    {
        _freshFrames++;
        var readbackTicks = submitTicks + finished - mapStarted;
        _readbackTicks += readbackTicks;
        _maxReadbackTicks = Math.Max(_maxReadbackTicks, readbackTicks);
        _maxStagingAgeTicks = Math.Max(_maxStagingAgeTicks, mapStarted - submittedAt);
        _maxMapTicks = Math.Max(_maxMapTicks, mapped - mapStarted);
        _maxPixelCopyTicks = Math.Max(_maxPixelCopyTicks, copied - mapped);
    }

    public WindowsScreenCaptureTimingSample? TakeSample(TimeSpan now, int fps)
    {
        var window = now - _windowStart;
        if (window < SampleInterval) return null;

        var sample = new WindowsScreenCaptureTimingSample(window.TotalMilliseconds, fps,
            Interlocked.Exchange(ref _frameArrivals, 0), _freshFrames, _cachedFrames, _supersededSurfaces,
            _missedDeadlines, _missedBeforeReadback, _missedAfterDelay, _maxWakeLateMs,
            _freshFrames == 0 ? 0 : Milliseconds(_readbackTicks) / _freshFrames,
            Milliseconds(_maxReadbackTicks), Milliseconds(_maxMapTicks), Milliseconds(_maxPixelCopyTicks),
            _readbackBusy, _readbackQueueDrops, Milliseconds(_maxStagingAgeTicks));
        _windowStart = now;
        _freshFrames = _cachedFrames = _supersededSurfaces = 0;
        _missedDeadlines = _missedBeforeReadback = _missedAfterDelay = 0;
        _readbackTicks = _maxReadbackTicks = _maxMapTicks = _maxPixelCopyTicks = 0;
        _maxWakeLateMs = 0;
        _readbackBusy = _readbackQueueDrops = 0;
        _maxStagingAgeTicks = 0;
        return sample;
    }

    private static double Milliseconds(long ticks) => Stopwatch.GetElapsedTime(0, ticks).TotalMilliseconds;
}
