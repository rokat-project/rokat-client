namespace Rokat.Client.Application.DirectMessages;

public enum DirectCallState
{
    Incoming,
    Calling,
    Connecting,
    Connected,
    Ending
}

public enum DirectCallRoute
{
    Unknown,
    Direct,
    Relay
}

internal enum DirectCallSignalKind
{
    Invite = 1,
    Accept,
    Decline,
    End,
    Busy,
    Offer,
    Answer,
    RestartNeeded,
    RestartOffer,
    RestartAnswer,
    IceCandidates,
    IceComplete
}

public sealed record DirectCallOverview(
    Guid Id,
    DirectConversationKey Conversation,
    string PeerName,
    DirectCallState State,
    DirectCallRoute Route);

internal sealed record DirectCallPeer(
    DirectConversationKey Key,
    string Name,
    Guid Id,
    long Generation,
    long LocalGeneration,
    Guid PeerInboxId,
    DirectMessagePublicIdentity Identity);

internal sealed record DirectCallSignalArrival(DirectCallPeer Peer, DirectCallSignal Signal);

internal enum DirectInvitationDeviceAction { Keep, SilenceLocally, Stop }

/// <summary>Separates local alerts from accepting an invitation on one of the eligible devices.</summary>
internal static class DirectInvitationDevicePolicy
{
    // The active-device preference filters messages. Invitations ring on every enabled installation.
    internal static bool ShouldAlert(DeviceNotificationMode mode, bool doNotDisturb, bool conversationAllows) =>
        !doNotDisturb && conversationAllows &&
        mode is DeviceNotificationMode.ActiveDeviceOnly or DeviceNotificationMode.AllDevices
            or DeviceNotificationMode.ThisDeviceOnly;

    internal static DirectInvitationDeviceAction Decide(DirectInvitationState state, bool incoming,
        Guid localInboxId, Guid acceptedInboxId) => state switch
        {
            DirectInvitationState.Declined or DirectInvitationState.Expired or DirectInvitationState.Ended =>
                DirectInvitationDeviceAction.Stop,
            DirectInvitationState.Accepted when incoming && acceptedInboxId != Guid.Empty &&
                localInboxId != acceptedInboxId => DirectInvitationDeviceAction.SilenceLocally,
            _ => DirectInvitationDeviceAction.Keep
        };
}

/// <summary>Bounds SDP fragments independently of the encrypted SignalR envelope size.</summary>
internal sealed record DirectCallSignal(
    Guid CallId,
    DirectCallSignalKind Kind,
    string? Description = null,
    int Part = 0,
    int Count = 0,
    int RestartRound = 0,
    string[]? Candidates = null,
    string? IceUsernameFragment = null,
    DateTimeOffset? InvitedUtc = null,
    long LogicalTime = 0)
{
    internal const string Prefix = "rokat-call/1:";
    internal const int FragmentSize = 6_000;
    internal const int MaximumFragments = 8;
    internal const int MaximumIceCandidates = 64;
    internal const int MaximumBatchCandidates = 8;

    internal bool IsValid => CallId != Guid.Empty && Enum.IsDefined(Kind) &&
                             Kind switch
                             {
                                 DirectCallSignalKind.RestartOffer or DirectCallSignalKind.RestartAnswer =>
                                     RestartRound > 0,
                                 DirectCallSignalKind.RestartNeeded => RestartRound >= 0,
                                 _ => RestartRound == 0
                             } &&
                             Kind switch
                             {
                                 DirectCallSignalKind.Offer or DirectCallSignalKind.Answer or
                                     DirectCallSignalKind.RestartOffer or DirectCallSignalKind.RestartAnswer =>
                                     Description is { Length: > 0 and <= FragmentSize } &&
                                     Count is > 0 and <= MaximumFragments &&
                                     Part >= 0 && Part < Count && Candidates is null && IceUsernameFragment is null,
                                 DirectCallSignalKind.IceCandidates => ValidIceHeader && Candidates is
                                 { Length: > 0 and <= MaximumBatchCandidates }
                                     && Candidates.All(candidate => candidate is { Length: > 0 and <= 2048 })
                                     && Candidates.Sum(candidate => candidate.Length) <= FragmentSize,
                                 DirectCallSignalKind.IceComplete => ValidIceHeader && Candidates is null,
                                 _ => Description is null && Candidates is null && IceUsernameFragment is null &&
                                      Part == 0 && Count == 0
                             };

    private bool ValidIceHeader => Description is null && Part == 0 && Count == 0 &&
                                   IceUsernameFragment is { Length: >= 4 and <= 256 } &&
                                   !IceUsernameFragment.Any(char.IsWhiteSpace);
}
