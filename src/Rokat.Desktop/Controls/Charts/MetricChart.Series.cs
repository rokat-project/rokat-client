using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using LiveChartsCore;
using LiveChartsCore.Defaults;
using LiveChartsCore.Drawing;
using LiveChartsCore.SkiaSharpView;
using LiveChartsCore.SkiaSharpView.Drawing.Geometries;
using Rokat.Desktop.Models.Charts;

namespace Rokat.Desktop.Controls.Charts;

/// <summary>Reuses chart series and updates their legends while preserving measured point values.</summary>
public sealed partial class MetricChart
{
    private void UpdateSeries(bool rebuild, MetricHistory history, MetricSnapshot snapshot, double secondarySize,
        MetricSample[] displayedSamples)
    {
        var colors = new[] { AccentBrush, SecondaryBrush, WarningBrush, MutedBrush };
        var existingSeries = rebuild ? [] : _chart.Series.ToArray();
        var series = new List<ISeries>();
        for (var i = 0; i < history.Series.Length; i++)
        {
            var color = colors[i % colors.Length];
            var label = Text(history.Series[i]);
            ColumnSeries<ObservablePoint> item;
            if (i < existingSeries.Length && existingSeries[i] is ColumnSeries<ObservablePoint> column)
            {
                column.Values = Values(displayedSamples, i, column.Values);
                item = column;
            }
            else
            {
                item = new ColumnSeries<ObservablePoint>
                {
                    Values = Values(displayedSamples, i),
                    Name = label,
                    Fill = Paint(color),
                    Stroke = null,
                    Rx = 0,
                    Ry = 0,
                    Padding = FollowLatest ? 0.5 : Compact ? 1 : 2,
                    MaxBarWidth = Compact ? 14 : 20,
                    Pivot = history.Minimum,
                    XToolTipLabelFormatter = point => history.Bars
                        ? CategoryLabel(_lastSnapshot ?? snapshot, point.Coordinate.SecondaryValue)
                        : MeasurementTimeLabel(point.Coordinate.SecondaryValue),
                    YToolTipLabelFormatter = point =>
                        MetricValueFormatter.Format(point.Coordinate.PrimaryValue, history.Unit)
                };
                item.PointMeasured += point =>
                {
                    // Draw measured floor values as a two-pixel mark while retaining the tooltip value.
                    if (!(point.Context.DataSource is ObservablePoint { Y: { } floorValue } &&
                        floorValue.Equals(history.Minimum) && point.Context.Visual is RoundedRectangleGeometry visual)) return;

                    // Geometry getters expose the current animated position, not its destination.
                    // Anchor silence to the real floor instead of nudging that moving position each refresh.
                    visual.Y = (float)_chart.ScaleDataToPixels(
                        new LvcPointD(point.Coordinate.SecondaryValue, history.Minimum)).Y - 2;
                    visual.Height = 2;
                };
            }

            series.Add(item);
            var latest = snapshot.Samples.LastOrDefault()?.Values[i];
            var legendText = history.Bars
                ? label
                : label + " · " + (latest is { } value ? MetricValueFormatter.Format(value, history.Unit) : "—");
            if (!rebuild)
            {
                ((TextBlock)((StackPanel)_legend.Children[i]).Children[1]).Text = legendText;
                continue;
            }

            var legendItem = new StackPanel
            { Orientation = Orientation.Horizontal, Spacing = 5, Margin = new Thickness(0, 0, 14, 0) };
            legendItem.Children.Add(new Border
            { Width = 6, Height = 12, Background = color, VerticalAlignment = VerticalAlignment.Center });
            legendItem.Children.Add(new TextBlock
            {
                Text = legendText,
                FontSize = secondarySize,
                Foreground = MutedBrush,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = Math.Max(120, Bounds.Width - 40)
            });
            _legend.Children.Add(legendItem);
        }

        if (rebuild) _chart.Series = series;
    }
}
