namespace Rokat.Client.Application.DirectMessages;

internal enum DirectCallLeaseAction { Allow, Wait, Pause, End }

/// <summary>Keeps an accepted call recoverable while bounding media use without a confirmed peer lease.</summary>
internal static class DirectCallLeasePolicy
{
    internal static DirectCallLeaseAction Decide(DirectMessageInbox.CallLeaseStatus status, bool established,
        long millisecondsSinceGrant)
    {
        switch (status)
        {
            case DirectMessageInbox.CallLeaseStatus.Granted:
                return DirectCallLeaseAction.Allow;
            case DirectMessageInbox.CallLeaseStatus.Denied:
                return DirectCallLeaseAction.End;
            case DirectMessageInbox.CallLeaseStatus.PeerUnavailable:
            case DirectMessageInbox.CallLeaseStatus.HubUnavailable:
            default:
                break;
        }
        if (!established)
            return status == DirectMessageInbox.CallLeaseStatus.PeerUnavailable || millisecondsSinceGrant >= 6_000
                ? DirectCallLeaseAction.End : DirectCallLeaseAction.Wait;
        if (millisecondsSinceGrant >= 30_000) return DirectCallLeaseAction.End;
        return status == DirectMessageInbox.CallLeaseStatus.PeerUnavailable || millisecondsSinceGrant >= 6_000
            ? DirectCallLeaseAction.Pause : DirectCallLeaseAction.Wait;
    }
}
