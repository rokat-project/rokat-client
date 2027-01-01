using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;
using Rokat.Desktop.Models.Charts;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Projects server history and storage accounting into theme-independent chart snapshots.</summary>
public sealed partial class AdministrationViewModel
{
    public double QuotaCapacityBytes => _fileUsage?.QuotaBytes ?? 0;
    public double QuotaUsedBytes => _fileUsage?.UsedBytes ?? 0;
    public double QuotaCommittedBytes => QuotaUsedBytes + (_fileUsage?.ReservedBytes ?? 0);
    public TextValue QuotaSummary => _fileUsage is { } usage
        ? TextValue.Resource("UiCountOfTotal", FormatBytes(usage.UsedBytes), FormatBytes(usage.QuotaBytes))
        : "—";
    public TextValue QuotaPercent => QuotaCapacityBytes > 0
        ? TextValue.Resource("UiPercentUsed", TextValue.Number(100 * QuotaUsedBytes / QuotaCapacityBytes, "0.#"))
        : "—";
    public TextValue QuotaReservedValue => _fileUsage is { } usage ? FormatBytes(usage.ReservedBytes) : "—";
    public TextValue QuotaAvailableValue => _fileUsage is { } usage ? FormatBytes(usage.AvailableBytes) : "—";
    public bool HasQuotaUsage => _fileUsage is not null;
    public TextValue ServerDiskUsage => _fileUsage is { } usage &&
        (usage.FreeDiskBytes.HasValue || usage.TotalDiskBytes.HasValue)
        ? TextValue.Resource("AdminServerDiskUsage", usage.FreeDiskBytes is { } free ? FormatBytes(free) : "—",
            usage.TotalDiskBytes is { } total ? FormatBytes(total) : "—")
        : "—";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedMetricHistory), nameof(HasSelectedMetricHistory))]
    public partial AdministrationMetricItem? SelectedChartMetric { get; set; }

    public bool HasSelectedMetricHistory => SelectedChartMetric is { } selected &&
        ChartHistory.Any(sample => sample.Metrics.Any(metric =>
            metric.Name == selected.Name && metric.Availability == "available" && metric.Value.HasValue));

    public MetricHistory? SelectedMetricHistory => SelectedChartMetric is not { } selected ? null :
        ServerHistory(selected.Name, selected.Label, selected.Unit switch
        {
            "bytes" => ChartUnit.Bytes,
            "percent" => ChartUnit.Percent,
            "milliseconds" => ChartUnit.Milliseconds,
            "seconds" => ChartUnit.Seconds,
            "cores" => ChartUnit.Cores,
            "messages/s" => ChartUnit.MessagesPerSecond,
            _ => ChartUnit.Number
        });

    private void RefreshServerCharts()
    {
        OnPropertyChanged(nameof(SelectedMetricHistory));
        OnPropertyChanged(nameof(HasSelectedMetricHistory));
    }

    private MetricHistory ServerHistory(string metric, TextValue caption, ChartUnit unit)
    {
        var history = new MetricHistory(caption, unit, caption)
        {
            Capacity = 1000,
            ColumnAggregation = metric == "storage.available_bytes"
                ? MetricColumnAggregation.Minimum
                : MetricColumnAggregation.Maximum
        };
        var points = new List<MetricSample>();
        DateTimeOffset? last = null;
        foreach (var sample in ChartHistory.OrderBy(sample => sample.CollectedAt))
        {
            if (last is { } previous && sample.CollectedAt - previous >
                TimeSpan.FromSeconds(Math.Max(1, sample.WindowSeconds) * 3))
                points.Add(new MetricSample(sample.CollectedAt.ToUnixTimeMilliseconds() - 1, [null]));
            var value = sample.Metrics.FirstOrDefault(reading => reading.Name == metric);
            points.Add(new MetricSample(sample.CollectedAt.ToUnixTimeMilliseconds(),
                [value is { Availability: "available" } ? value.Value : null]));
            last = sample.CollectedAt;
        }

        history.Replace(points);
        return history;
    }
}
