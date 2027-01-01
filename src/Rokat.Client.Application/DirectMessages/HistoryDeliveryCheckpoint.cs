namespace Rokat.Client.Application.DirectMessages;

/// <summary>Tracks deliveries that can be absent from a linked device's first history snapshot.</summary>
internal sealed class HistoryDeliveryCheckpoint
{
    private readonly HashSet<(Guid InboxId, long Generation)> _checked = [];
    private readonly HashSet<Guid> _unconfirmed = [];
    private long _lastDeferredSequence;

    internal bool AwaitingInbox { get; private set; }

    internal bool ObserveDevice(Guid inboxId, long generation, IReadOnlyList<DirectOutgoing> outbox)
    {
        // A device registered after server acceptance has no queued copy. A follow-up exchange
        // with the same device must not trigger another check for ordinary live messages.
        if (!_checked.Add((inboxId, generation))) return false;
        AwaitingInbox = true;
        _unconfirmed.Clear();
        foreach (var item in outbox)
            if (item is { Status: DirectMessageDeliveryStatus.Unknown, ResultUnknown: false } &&
                (item.Operation.Kind == DirectOperationKind.Message || item.IsMutation))
                _unconfirmed.Add(item.Request.EnvelopeId);
        return true;
    }

    internal void CompleteInboxCheck() => AwaitingInbox = false;

    internal void DeferEnvelope(long sequence)
    {
        // Pending pages are ordered by sequence. An unreadable copy may become applicable later.
        if (AwaitingInbox) _lastDeferredSequence = Math.Max(_lastDeferredSequence, sequence);
    }

    internal bool CoversIncoming(long sequence) => AwaitingInbox || sequence <= _lastDeferredSequence;

    internal bool ConfirmMergedReceipts(IReadOnlyList<DirectOutgoing> outbox)
    {
        if (_unconfirmed.Count == 0) return false;
        var changed = false;
        foreach (var item in outbox) changed |= ConfirmOutgoing(item);
        return changed;
    }

    internal bool ConfirmOutgoing(DirectOutgoing outgoing) =>
        (outgoing.Status != DirectMessageDeliveryStatus.Unknown || outgoing.ResultUnknown) &&
        _unconfirmed.Remove(outgoing.Request.EnvelopeId) &&
        outgoing.Status is DirectMessageDeliveryStatus.Queued or DirectMessageDeliveryStatus.Delivered;
}
