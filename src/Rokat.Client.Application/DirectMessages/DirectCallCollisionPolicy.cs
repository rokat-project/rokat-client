namespace Rokat.Client.Application.DirectMessages;

/// <summary>Chooses the same invitation when both peers start a call simultaneously.</summary>
internal static class DirectCallCollisionPolicy
{
    internal static bool ShouldYield(DirectCallPeer outgoing, Guid incomingId, DirectCallPeer incoming) =>
        outgoing.Key == incoming.Key && outgoing.LocalGeneration == incoming.LocalGeneration &&
        incomingId.CompareTo(outgoing.Id) < 0;

    internal static bool MatchesRoute(DirectCallPeer first, DirectCallPeer second) =>
        first.Key == second.Key && first.Generation == second.Generation &&
        first.LocalGeneration == second.LocalGeneration && first.PeerInboxId == second.PeerInboxId &&
        first.Identity == second.Identity;
}
