namespace Rokat.Client.Core.Connections;

/// <summary>Decides whether application or system activity prevents inactivity using already sampled facts.</summary>
internal static class ClientActivityPolicy
{
    public static bool IsActive(bool hasContinuousActivity, TimeSpan applicationIdle, TimeSpan? systemIdle,
        int timeoutMinutes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutMinutes);
        var timeout = TimeSpan.FromMinutes(timeoutMinutes);
        return hasContinuousActivity || applicationIdle < timeout || systemIdle < timeout;
    }
}
