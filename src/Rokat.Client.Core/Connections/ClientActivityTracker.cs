namespace Rokat.Client.Core.Connections;

/// <summary>Measures app-wide inactivity with a monotonic clock and explicit ongoing media activity.</summary>
public sealed class ClientActivityTracker(TimeProvider? timeProvider = null)
{
    public static ClientActivityTracker Shared { get; } = new();
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly Lock _sync = new();
    private readonly HashSet<string> _continuous = [];
    private ISystemActivitySource? _systemActivity;
    private long _lastActivity = (timeProvider ?? TimeProvider.System).GetTimestamp();
    private readonly long _started = (timeProvider ?? TimeProvider.System).GetTimestamp();
    private long? _lastInteraction;

    public void RecordInteraction()
    {
        lock (_sync)
        {
            _lastActivity = _clock.GetTimestamp();
            _lastInteraction = _lastActivity;
        }
    }

    /// <summary>Returns input age on a monotonic clock. Starting the app or streaming media is not an input event.</summary>
    public int? InteractionAgeMilliseconds(int timeoutMinutes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutMinutes);
        lock (_sync)
        {
            var age = _lastInteraction is { } last ? _clock.GetElapsedTime(last) : TimeSpan.MaxValue;
            if (_systemActivity?.GetIdleTime() is { } system && system >= TimeSpan.Zero &&
                system < _clock.GetElapsedTime(_started) && system < age) age = system;
            return age < TimeSpan.FromMinutes(timeoutMinutes)
                ? (int)Math.Clamp(age.TotalMilliseconds, 0, int.MaxValue) : null;
        }
    }

    public void SetSystemActivitySource(ISystemActivitySource source)
    {
        lock (_sync)
        {
            _systemActivity = source;
        }
    }

    public void SetContinuousActivity(string source, bool active)
    {
        lock (_sync)
        {
            var changed = active ? _continuous.Add(source) : _continuous.Remove(source);
            if (changed) _lastActivity = _clock.GetTimestamp();
        }
    }

    public bool IsActive(int timeoutMinutes)
    {
        lock (_sync)
        {
            return ClientActivityPolicy.IsActive(_continuous.Count > 0, _clock.GetElapsedTime(_lastActivity),
                _systemActivity?.GetIdleTime(), timeoutMinutes);
        }
    }
}
