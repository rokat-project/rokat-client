using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Connections;

/// <summary>Describes one independent saved-context restore attempt without exposing secrets.</summary>
public sealed record ConnectionRestoreResult(
    StoredServerContext StoredContext,
    ServerContext Context,
    AppApiError? Error = null,
    string? ServerCode = null)
{
    /// <summary>Indicates that discovery selected this entry while reconciling duplicate saved addresses.</summary>
    public bool IdentityVerified { get; init; }

    public ServerContextState State => Context.State;

    /// <summary>Returns the stable server code or local transport code for UI-safe rendering.</summary>
    public string? ErrorCode => ServerCode ?? Error?.ToString();
}
