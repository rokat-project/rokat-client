using LiveChartsCore.SkiaSharpView;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Charts;

namespace Rokat.Desktop.Controls.Charts;

/// <summary>Scales chart axes to categories, sample intervals and available plot space.</summary>
public sealed partial class MetricChart
{
    private void UpdateAxes(bool rebuild, MetricHistory history, double secondarySize, MetricSnapshot snapshot,
        double sampleInterval, TimeSpan window, int previousSampleCount)
    {
        var valueAxis = rebuild
            ? new Axis
            {
                MinLimit = history.Minimum,
                MaxLimit = history.Maximum,
                Labeler = value => MetricValueFormatter.Format(value, history.Unit),
                LabelsPaint = Paint(MutedBrush),
                SeparatorsPaint = null,
                TextSize = secondarySize,
                IsVisible = !Compact
            }
            : (Axis)_chart.YAxes.First();
        if (rebuild && history.Maximum is { } maximum)
        {
            // Add plot margins for the ceiling and floor glyphs without changing measurements.
            var margin = (maximum - history.Minimum) * 0.025;
            valueAxis.MinLimit = history.Minimum - margin;
            valueAxis.MaxLimit = maximum + margin;
        }

        if (history is { Unit: ChartUnit.Percent, Maximum: null })
            valueAxis.MaxLimit = Math.Max(100, snapshot.Samples.SelectMany(sample => sample.Values)
                .Where(value => value is not null).Select(value => value!.Value).DefaultIfEmpty(0).Max() * 1.1);
        if (rebuild)
        {
            if (history.Bars)
                _chart.XAxes =
                [
                    new Axis
                    {
                        Labels = (string[])[.. snapshot.Categories.Select(Text)], LabelsPaint = Paint(MutedBrush),
                        SeparatorsPaint = null, TextSize = secondarySize, MinStep = 1, UnitWidth = 1,
                        IsVisible = !Compact
                    }
                ];
            else
                _chart.XAxes =
                [
                    new Axis
                    {
                        Labeler = value =>
                            DateTimeOffset.FromUnixTimeMilliseconds((long)value).ToLocalTime()
                                .ToString("HH:mm:ss", Strings.Culture),
                        LabelsPaint = Paint(MutedBrush), SeparatorsPaint = null, TextSize = secondarySize,
                        IsVisible = !Compact, MinStep = 10_000, UnitWidth = sampleInterval
                    }
                ];

            _chart.YAxes = [valueAxis];
        }

        var horizontalAxis = (Axis)_chart.XAxes.First();
        if (history.Bars)
        {
            var availableWidth = Math.Max(48, _chart.Bounds.Width - secondarySize * 9);
            var labelSlots = Math.Max(1, (int)(availableWidth / (secondarySize * 7)));
            var step = Math.Max(1, (int)Math.Ceiling((double)snapshot.Categories.Length / labelSlots));
            var characters = Math.Max(3, (int)(availableWidth * step /
                                               Math.Max(1, snapshot.Categories.Length) / (secondarySize * 0.65)));
            horizontalAxis.MinStep = step;
            horizontalAxis.MinLimit = -0.5;
            horizontalAxis.MaxLimit = Math.Max(0.5, snapshot.Categories.Length - 0.5);
            horizontalAxis.Labels = (string[])[.. snapshot.Categories.Select(category =>
            {
                var text = Text(category);
                return text.Length <= characters ? text : text[..(characters - 1)] + "…";
            })];
        }
        else if ((Compact || (FollowLatest && _pause.IsChecked != true)) && snapshot.Samples.Length > 0)
        {
            var interval = SampleInterval(snapshot);
            horizontalAxis.UnitWidth = interval;
            horizontalAxis.MaxLimit = snapshot.Samples[^1].X + interval / 2;
            horizontalAxis.MinLimit = horizontalAxis.MaxLimit - window.TotalMilliseconds;
        }
        else if (rebuild || previousSampleCount <= 1)
        {
            if (snapshot.Samples.Length == 1)
            {
                horizontalAxis.MinLimit = snapshot.Samples[0].X - 2000;
                horizontalAxis.MaxLimit = snapshot.Samples[0].X + 2000;
            }
            else
            {
                horizontalAxis.MinLimit = null;
                horizontalAxis.MaxLimit = null;
            }
        }

        if (!history.Bars) horizontalAxis.UnitWidth = sampleInterval;
        if (Compact || history.Bars) return;

        var maximumValue = history.Maximum ?? valueAxis.MaxLimit ?? snapshot.Samples
            .SelectMany(sample => sample.Values)
            .Where(value => value is not null).Select(value => value!.Value)
            .DefaultIfEmpty(history.Minimum + 1).Max();
        var valueRange = maximumValue - history.Minimum;
        var valueIntervals = Math.Max(1, Math.Floor((_chart.Bounds.Height - secondarySize * 2.5) /
                                                    (secondarySize * 1.8)));
        valueAxis.MinStep = RoundedStep(Math.Max(valueRange, 0.000001) / valueIntervals);

        var latest = snapshot.Samples.LastOrDefault()?.X ?? 0;
        var earliest = snapshot.Samples.FirstOrDefault()?.X ?? latest;
        var span = Math.Max(1000, (horizontalAxis.MaxLimit ?? latest) - (horizontalAxis.MinLimit ?? earliest));
        var timeIntervals = Math.Max(1, Math.Floor((_chart.Bounds.Width - secondarySize * 7.5) /
                                                   (secondarySize * 6 + 16)));
        var wantedStep = span / timeIntervals;
        double[] timeSteps =
            [1000, 2000, 5000, 10000, 15000, 30000, 60000, 120000, 300000, 600000, 1800000, 3600000];
        horizontalAxis.MinStep = timeSteps.FirstOrDefault(step => step >= wantedStep, RoundedStep(wantedStep));
        horizontalAxis.ForceStepToMin = FollowLatest;
    }
}
