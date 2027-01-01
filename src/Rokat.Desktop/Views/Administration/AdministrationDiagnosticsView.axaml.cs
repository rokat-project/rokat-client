using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Localization;
using Rokat.Desktop.ViewModels.Administration;

namespace Rokat.Desktop.Views.Administration;

/// <summary>Shows paged service readings.</summary>
public sealed partial class AdministrationDiagnosticsView : UserControl
{
    private bool _measureQueued;
    private double _rowHeight;
    private double _fontSize;

    public AdministrationDiagnosticsView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => LocalizationService.Current.PropertyChanged += OnLanguageChanged;
        DetachedFromVisualTree += (_, _) => LocalizationService.Current.PropertyChanged -= OnLanguageChanged;
    }

    private void OnMetricsViewportChanged(object? sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width != e.PreviousSize.Width) _rowHeight = 0;
        QueueMeasure();
    }

    private void OnMetricsLayoutChanged(object? sender, SizeChangedEventArgs e) => QueueMeasure();

    private void OnLanguageChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(LocalizationService.Language)) return;
        _rowHeight = 0;
        if (DataContext is AdministrationViewModel model) model.RefreshMetricPage(true);
        QueueMeasure();
    }

    private void QueueMeasure()
    {
        if (_measureQueued) return;
        _measureQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _measureQueued = false;
            if (!this.IsAttachedToVisualTree() || DataContext is not AdministrationViewModel model ||
                MetricsViewport.Bounds.Height <= 0) return;
            var rows = VisibleMetricList.GetVisualDescendants().OfType<Border>()
                .Where(row => row.Classes.Contains("adminTableRow") && row.Bounds.Height > 0).ToArray();
            if (rows.Length == 0 || rows[0].TranslatePoint(default, MetricsViewport) is not { } origin) return;

            // Keep the same capacity when paging onto a shorter last page.
            var fontSize = rows[0].GetVisualDescendants().OfType<TextBlock>().FirstOrDefault()?.FontSize ?? 0;
            if (_fontSize != fontSize)
            {
                _fontSize = fontSize;
                _rowHeight = 0;
            }
            _rowHeight = Math.Max(_rowHeight, rows.Max(row => row.Bounds.Height));
            var room = MetricsViewport.Bounds.Height - MetricsViewport.Padding.Bottom - origin.Y -
                       MetricsViewport.Offset.Y - 3;
            var pagerHeight = MetricsFooter.Bounds.Height;
            var fitsOnOnePage = _rowHeight * model.MetricPager.Count <= room + pagerHeight;
            if (fitsOnOnePage) room += pagerHeight;
            model.MetricPager.SetPageSize(Math.Max(1, (int)Math.Floor(room / _rowHeight)));
        }, DispatcherPriority.Background);
    }
}
