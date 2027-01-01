using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Filters diagnostic readings by tab and by their localized or technical name.</summary>
public sealed partial class AdministrationViewModel
{
    [ObservableProperty] public partial bool ShowProcessMetrics { get; private set; } = true;
    [ObservableProperty] public partial string MetricSearch { get; set; } = string.Empty;

    private static bool IsProcessReading(AdministrationMetricItem metric) =>
        metric.Name.StartsWith("process.", StringComparison.Ordinal);

    private IEnumerable<AdministrationMetricItem> FilteredMetrics => Metrics.Where(metric =>
        IsProcessReading(metric) == ShowProcessMetrics &&
        (string.IsNullOrWhiteSpace(MetricSearch) ||
         metric.Name.Contains(MetricSearch.Trim(), StringComparison.OrdinalIgnoreCase) ||
         LocalizationService.Current.Render(metric.Label).Contains(MetricSearch.Trim(), StringComparison.CurrentCultureIgnoreCase)));

    public bool HasFilteredMetrics => FilteredMetrics.Any();
    public bool HasMetricReadings => Metrics.Count > 0;

    partial void OnShowProcessMetricsChanged(bool value) => RefreshMetricPage(true);
    partial void OnMetricSearchChanged(string value) => RefreshMetricPage(true);

    [RelayCommand] private void ShowProcessReadings() => ShowProcessMetrics = true;
    [RelayCommand] private void ShowServiceReadings() => ShowProcessMetrics = false;

    internal void RefreshMetricPage(bool reset = false)
    {
        MetricPager.Update(FilteredMetrics.Count(), reset);
        OnPropertyChanged(nameof(PagedMetrics));
        OnPropertyChanged(nameof(HasFilteredMetrics));
        OnPropertyChanged(nameof(HasMetricReadings));
    }
}
