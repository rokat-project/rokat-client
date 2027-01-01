namespace Rokat.Client.Core.Diagnostics;

/// <summary>Describes completed send attempts; latency statistics describe only the retained samples, not evicted details or recipient delivery.</summary>
public sealed record ChatConfirmationSnapshot(
    Guid MeasurementId,
    string Source,
    DateTimeOffset StartedAt,
    DateTimeOffset ObservedAt,
    long ConfirmedAttempts,
    long FailedAttempts,
    long CancelledAttempts,
    int RetainedSampleCount,
    long EvictedSampleCount,
    double? P50Milliseconds,
    double? P95Milliseconds,
    double? MinimumMilliseconds,
    double? MaximumMilliseconds,
    IReadOnlyList<double> DurationSamplesMilliseconds);

/// <summary>Collects bounded numerical sender confirmation measurements independently for one opt-in client/server measurement.</summary>
public sealed class ChatConfirmationMetrics
{
    private readonly Lock _sync = new();
    private readonly TimeProvider _clock;
    private readonly DateTimeOffset _startedAt;
    private readonly Guid _measurementId = Guid.NewGuid();
    private readonly double[] _durations;
    private int _nextSample;
    private int _sampleCount;
    private long _confirmedAttempts;
    private long _failedAttempts;
    private long _cancelledAttempts;

    public ChatConfirmationMetrics(int capacity = 1024, TimeProvider? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _clock = clock ?? TimeProvider.System;
        _startedAt = _clock.GetUtcNow();
        _durations = new double[capacity];
    }

    public long StartAttempt()
    {
        return _clock.GetTimestamp();
    }

    public void RecordConfirmed(long startedTimestamp)
    {
        var milliseconds = _clock.GetElapsedTime(startedTimestamp, _clock.GetTimestamp()).TotalMilliseconds;
        lock (_sync)
        {
            _confirmedAttempts++;
            _durations[_nextSample] = milliseconds;
            _nextSample = (_nextSample + 1) % _durations.Length;
            _sampleCount = Math.Min(_sampleCount + 1, _durations.Length);
        }
    }

    public void RecordFailed()
    {
        lock (_sync)
        {
            _failedAttempts++;
        }
    }

    public void RecordCancelled()
    {
        lock (_sync)
        {
            _cancelledAttempts++;
        }
    }

    public ChatConfirmationSnapshot Snapshot()
    {
        lock (_sync)
        {
            var samples = new double[_sampleCount];
            var oldest = _sampleCount == _durations.Length ? _nextSample : 0;
            for (var index = 0; index < samples.Length; index++)
                samples[index] = _durations[(oldest + index) % _durations.Length];
            var sorted = samples.ToArray();
            Array.Sort(sorted);
            return new ChatConfirmationSnapshot(_measurementId, "rokat.client.signalr", _startedAt, _clock.GetUtcNow(),
                _confirmedAttempts, _failedAttempts, _cancelledAttempts, _sampleCount,
                _confirmedAttempts - _sampleCount,
                Percentile(sorted, 0.50), Percentile(sorted, 0.95),
                sorted.Length == 0 ? null : sorted[0], sorted.Length == 0 ? null : sorted[^1],
                Array.AsReadOnly(samples));
        }
    }

    private static double? Percentile(double[] sorted, double fraction)
    {
        return sorted.Length == 0 ? null : sorted[(int)Math.Ceiling(sorted.Length * fraction) - 1];
    }
}
