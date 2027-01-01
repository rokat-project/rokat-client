namespace Rokat.Desktop.ViewModels.Administration;

internal enum NetworkQuotaLevel { Normal, Warning, Critical, Full }

/// <summary>Uses the committed byte limit for owner alerts, independently of any draft in the quota editor.</summary>
internal readonly record struct NetworkStorageUsage(long Bytes, long Limit)
{
    public static NetworkStorageUsage From(NetworkSettingsDto value) =>
        new((long)Math.Clamp((decimal)value.ProfileBytes + value.RecommendationBytes, 0, long.MaxValue),
            value.Options.QuotaBytes);

    public decimal Percent => Limit <= 0 ? 0 : Bytes * 100m / Limit;
    public NetworkQuotaLevel Level => Percent switch
    {
        >= 100 => NetworkQuotaLevel.Full,
        >= 90 => NetworkQuotaLevel.Critical,
        >= 80 => NetworkQuotaLevel.Warning,
        _ => NetworkQuotaLevel.Normal
    };
}

/// <summary>Reports only upward crossings observed for each server and owner during this app session.</summary>
internal sealed class NetworkQuotaAlerts
{
    private readonly Dictionary<(Guid Instance, Guid Owner), NetworkQuotaLevel> _levels = [];

    public bool Observe(Guid owner, NetworkSettingsDto settings, out NetworkQuotaLevel level)
    {
        var key = (settings.InstanceId, owner);
        level = settings.Options.Enabled && (settings.Options.Profiles || settings.Options.Recommendations)
            ? NetworkStorageUsage.From(settings).Level : NetworkQuotaLevel.Normal;
        var previous = _levels.GetValueOrDefault(key);
        if (level == NetworkQuotaLevel.Normal) _levels.Remove(key);
        else _levels[key] = level;
        return level > previous;
    }
}
