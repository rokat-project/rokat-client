namespace Rokat.Desktop.Infrastructure.Animation;

/// <summary>Integrates a bounded, critically damped wheel target independently of the display refresh rate.</summary>
internal sealed class WheelScrollMotion
{
    private const double WheelDistance = 120;
    private const double MaximumPendingDistance = 600;
    private const double Response = 24;
    private const double MaximumFrameDistance = 56;
    private double _remaining;
    private double _velocity;

    public bool IsActive => _remaining != 0;

    public void Push(double delta)
    {
        var distance = -delta * WheelDistance;
        // Reversing the wheel must reverse the next frame, even during a fast fling.
        if (_remaining * distance < 0) Reset();
        _remaining = Math.Clamp(_remaining + distance, -MaximumPendingDistance, MaximumPendingDistance);
    }

    public double Advance(double elapsedSeconds)
    {
        var elapsed = Math.Clamp(elapsedSeconds, 0, 0.05);
        if (!IsActive || elapsed == 0) return 0;
        var decay = Math.Exp(-Response * elapsed);
        var coefficient = Response * _remaining - _velocity;
        var remaining = (_remaining + coefficient * elapsed) * decay;
        var step = Math.Clamp(_remaining - remaining, -MaximumFrameDistance, MaximumFrameDistance);
        _velocity = (_velocity + Response * coefficient * elapsed) * decay;
        _remaining -= step;
        if (!(Math.Abs(_remaining) < 0.05 && Math.Abs(_velocity) < 1)) return step;
        step += _remaining;
        Reset();
        return step;
    }

    public void Reset()
    {
        _remaining = 0;
        _velocity = 0;
    }
}
