namespace Rokat.Client.Core.Transport;

/// <summary>Receives identities verified and persisted by the caller before authenticated requests.</summary>
public interface IServerTrustReceiver
{
    void Trust(Uri origin, Guid instanceId, string identityKey);

    /// <summary>Isolates a new address of a trusted instance until login commits it. Returns null for a saved address.</summary>
    IServerConnectionAttempt? BeginAttempt(Uri origin, Guid instanceId, string identityKey);
}

/// <summary>Registers historical keys and retires/replaces a single immutable origin scope after explicit review.</summary>
public interface IServerTrustTransitionReceiver
{
    void TrustHistoricalIdentity(Uri retiredOrigin, Guid instanceId, string identityKey);
    void BeginTrustChange(Connections.ServerTrustChange change);
    void CompleteTrustChange(Connections.ServerTrustChange change);
    void AbortTrustChange(Connections.ServerTrustChange change);
}
