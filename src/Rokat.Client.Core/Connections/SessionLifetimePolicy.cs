namespace Rokat.Client.Core.Connections;

/// <summary>Decides renewal and expiry using explicit server time without reading transport clocks.</summary>
internal static class SessionLifetimePolicy
{
    public static bool IsExpired(DateTimeOffset expiresAt, DateTimeOffset? serverNow) =>
        serverNow is { } now && expiresAt <= now;
}
