using LiveChartsCore.SkiaSharpView;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Charts;

namespace Rokat.Desktop.Controls.Charts;

/// <summary>Groups a dense single-series time chart into equal intervals and retains each extreme measurement.</summary>
public sealed partial class MetricChart
{
    internal sealed record GroupedColumns(MetricSample[] Samples, IReadOnlyDictionary<double, double> MeasurementTimes,
        double Interval);

    internal static GroupedColumns? GroupColumns(MetricSample[] samples, MetricColumnAggregation aggregation,
        double sampleInterval, int maxColumns)
    {
        if (aggregation == MetricColumnAggregation.None || samples.Length <= maxColumns) return null;

        // Anchor intervals to the clock so advancing the history does not shift every column.
        var span = samples[^1].X - samples[0].X;
        var interval = sampleInterval * Math.Max(1, Math.Ceiling(span / (maxColumns - 1) / sampleInterval));
        var columns = new List<MetricSample>();
        var times = new Dictionary<double, double>();
        foreach (var group in samples.GroupBy(sample => Math.Floor(sample.X / interval)))
        {
            var measured = group.Where(sample => sample.Values[0].HasValue);
            var extreme = aggregation == MetricColumnAggregation.Minimum
                ? measured.MinBy(sample => sample.Values[0])
                : measured.MaxBy(sample => sample.Values[0]);
            var center = (group.Key + 0.5) * interval;
            columns.Add(new MetricSample(center, [extreme?.Values[0]]));
            if (extreme is not null) times.Add(center, extreme.X);
        }

        return new GroupedColumns([.. columns], times, interval);
    }

    private bool IsZoomedForDetails(int maxColumns) =>
        _chart.XAxes.FirstOrDefault() is Axis { MinLimit: { } start, MaxLimit: { } end } &&
        end > start && end - start <= _sampleInterval * maxColumns;

    private string MeasurementTimeLabel(double position)
    {
        var timestamp = _measurementTimes?.GetValueOrDefault(position, position) ?? position;
        return DateTimeOffset.FromUnixTimeMilliseconds((long)timestamp)
            .ToLocalTime().ToString("HH:mm:ss", Strings.Culture);
    }
}
