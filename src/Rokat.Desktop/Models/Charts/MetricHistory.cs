using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Charts;

public enum ChartUnit
{
    Number,
    Percent,
    Bytes,
    BytesPerSecond,
    Milliseconds,
    Seconds,
    Cores,
    MessagesPerSecond,
    Decibels,
    Megabits,
    FramesPerSecond
}

public enum MetricColumnAggregation
{
    None,
    Maximum,
    Minimum
}

public sealed record MetricSample(double X, double?[] Values, bool Highlighted = false);

public sealed record MetricSnapshot(long Version, MetricSample[] Samples, TextValue[] Categories);

/// <summary>Keeps bounded, thread-safe presentation measurements independently of the chart renderer.</summary>
public sealed class MetricHistory(TextValue title, ChartUnit unit, params TextValue[] series)
{
    private readonly Lock _gate = new();
    private readonly List<MetricSample> _samples = [];
    private TextValue[] _categories = [];
    private long _version;
    public TextValue Title { get; } = title;
    public ChartUnit Unit { get; } = unit;
    public TextValue[] Series { get; } = series;
    public int Capacity { get; init; } = 180;
    public TimeSpan Window { get; init; } = TimeSpan.FromMinutes(5);
    public double Minimum { get; init; }
    public double? Maximum { get; init; }
    public bool Bars { get; init; }
    public MetricColumnAggregation ColumnAggregation { get; init; }
    public TextValue? HighlightLabel { get; init; }
    public Action<int>? CategorySelected { get; set; }

    public long Version
    {
        get
        {
            lock (_gate)
            {
                return _version;
            }
        }
    }

    public void Add(DateTimeOffset time, params double?[] values)
    {
        AddHighlighted(time, false, values);
    }

    public void AddHighlighted(DateTimeOffset time, bool highlighted, params double?[] values)
    {
        lock (_gate)
        {
            var x = time.ToUnixTimeMilliseconds();
            // A discontinuity has a visible break even when the source did not supply a null sample.
            if (_samples.Count > 0 && x - _samples[^1].X > 10_000)
                _samples.Add(new MetricSample(x - 1, new double?[Series.Length]));
            _samples.Add(new MetricSample(x, Normalize(values), highlighted));
            var since = x - Window.TotalMilliseconds;
            _samples.RemoveAll(sample => sample.X < since);
            if (_samples.Count > Capacity) _samples.RemoveRange(0, _samples.Count - Capacity);
            _version++;
        }
    }

    public void Replace(IEnumerable<MetricSample> samples, TextValue[]? categories = null)
    {
        lock (_gate)
        {
            _samples.Clear();
            _samples.AddRange(samples.TakeLast(Capacity).Select(sample =>
                sample with { Values = Normalize(sample.Values) }));
            _categories = categories?.ToArray() ?? [];
            _version++;
        }
    }

    public void Clear()
    {
        Replace([]);
    }

    public MetricSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new MetricSnapshot(_version, [.. _samples], [.. _categories]);
        }
    }

    private double?[] Normalize(double?[] values)
    {
        return [.. Enumerable.Range(0, Series.Length)
            .Select(index => index < values.Length && values[index] is { } value && double.IsFinite(value)
                ? (double?)value
                : null)];
    }
}
