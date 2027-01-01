using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Charts;

namespace Rokat.Desktop.Controls.Charts;

/// <summary>Formats metric values and durations with localized units.</summary>
internal static class MetricValueFormatter
{
    public static string FormatDuration(TimeSpan duration)
    {
        var (value, key) = duration.TotalHours >= 1 ? (duration.TotalHours, "UiHours")
            : duration.TotalMinutes >= 1 ? (duration.TotalMinutes, "UiMinutes")
            : (duration.TotalSeconds, "UiSeconds");
        return string.Format(Strings.Culture, Strings.Get(key), value.ToString("0.#", Strings.Culture));
    }

    public static string Format(double value, ChartUnit unit)
    {
        if (!double.IsFinite(value)) return "—";
        var culture = Strings.Culture;
        if (unit is ChartUnit.Bytes or ChartUnit.BytesPerSecond)
        {
            var scale = Math.Abs(value) >= 1073741824 ? (1073741824d, "GiB")
                : Math.Abs(value) >= 1048576 ? (1048576d, "MiB")
                : Math.Abs(value) >= 1024 ? (1024d, "KiB") : (1d, "B");
            return (value / scale.Item1).ToString("0.#", culture) + " " + scale.Item2 +
                   (unit == ChartUnit.BytesPerSecond ? Strings.Get("ChartPerSecond") : "");
        }

        var number = value.ToString("0.##", culture);
        if (unit is ChartUnit.Seconds or ChartUnit.Cores or ChartUnit.MessagesPerSecond)
        {
            var key = unit switch
            {
                ChartUnit.Seconds => "UiSeconds",
                ChartUnit.Cores => "AdminMetricUnitCores",
                _ => "AdminMetricUnitMessageRate"
            };
            return string.Format(culture, Strings.Get(key), number);
        }
        var suffix = unit switch
        {
            ChartUnit.Percent => "%",
            ChartUnit.Milliseconds => " " + Strings.Get("UiMillisecondsUnit"),
            ChartUnit.Decibels => " dBFS",
            ChartUnit.Megabits => " " + Strings.Get("UiMegabitsPerSecondUnit"),
            ChartUnit.FramesPerSecond => " FPS",
            _ => ""
        };
        return number + suffix;
    }
}
