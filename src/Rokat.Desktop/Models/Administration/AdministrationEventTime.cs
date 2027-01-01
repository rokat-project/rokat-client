using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Formats the local time of a list event, keeping older dates unambiguous.</summary>
internal static class AdministrationEventTime
{
    public static TextValue Format(DateTimeOffset timestamp)
    {
        var local = timestamp.ToLocalTime();
        var today = DateTime.Today;
        var time = TextValue.Raw("{0:t}", local);
        if (local.Date == today) return time;
        return local.Date == today.AddDays(-1)
            ? TextValue.Resource("YesterdayAt", time)
            : TextValue.Raw("{0:g}", local);
    }
}
