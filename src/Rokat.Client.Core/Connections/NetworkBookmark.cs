namespace Rokat.Client.Core.Connections;

/// <summary>A visible server saved before the first login. It grants no access to the community.</summary>
public sealed record NetworkBookmark(Guid InstanceId, Uri ServerAddress, string DisplayName, string ServerName,
    string? ServerIdentityKey = null, string? PendingConnectionLinkCode = null)
{
    public override string ToString() => $"{nameof(NetworkBookmark)} {{ InstanceId = {InstanceId:D} }}";

    public static bool IsUnjoined(StoredServerContext entry) =>
        entry.UserId == Guid.Empty && string.IsNullOrEmpty(entry.ProfileSecret) && entry.Session is null;

    /// <summary>Creates fresh local installation material, just like adding a disconnected server from search.</summary>
    public StoredServerContext CreateLocalEntry() =>
        new ServerContext(ServerAddress, InstanceId, DisplayName, null, state: ServerContextState.Disconnected,
            autoConnect: false, serverName: ServerName, serverIdentityKey: ServerIdentityKey,
            pendingConnectionLinkCode: PendingConnectionLinkCode).ToStored();
}
