namespace Rokat.Media.Video;

/// <summary>Samples a video source on fixed deadlines with tolerance for capture timestamp rounding.</summary>
internal struct VideoFrameCadence
{
    private int _fps;
    private TimeSpan _lastAccepted;
    private TimeSpan _nextDue;

    public bool TryTake(TimeSpan timestamp, int fps)
    {
        var interval = TimeSpan.FromSeconds(1d / fps);
        if (_fps != fps || timestamp < _lastAccepted)
        {
            _fps = fps;
            _lastAccepted = timestamp;
            _nextDue = timestamp + interval;
            return true;
        }

        // Capture clocks may round a 60 fps interval down to 16 ms.
        var tolerance = TimeSpan.FromTicks(Math.Min(TimeSpan.TicksPerMillisecond * 2, interval.Ticks / 8));
        if (timestamp + tolerance < _nextDue) return false;

        _lastAccepted = timestamp;
        _nextDue += interval;
        if (_nextDue <= timestamp) _nextDue = timestamp + interval;
        return true;
    }
}
