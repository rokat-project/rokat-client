namespace Rokat.Client.Application.DirectMessages;

internal sealed record HistoryDialog(string Name, string? PeerKey, string? VerifiedFingerprint, bool Muted,
    long Revision, Guid DeviceId);

internal sealed record HistoryReceipt(Guid EnvelopeId, DirectMessageDeliveryStatus Status, DateTimeOffset ExpiresAt);

/// <summary>Allow-list for sharing history. Credentials, ratchets, delivery ciphertext and paths are local.</summary>
internal sealed record HistoryChange(Guid PeerId, HistoryDialog? Dialog = null, DirectOperation? Operation = null,
    HistoryReceipt? Receipt = null, DirectMessageSavedFile? File = null, Guid? Read = null)
{
    internal static IEnumerable<HistoryChange> Capture(DirectInboxState state, Guid owner)
    {
        var outgoing = state.Outbox.ToDictionary(item => (item.PeerId, item.Operation.OperationId));
        foreach (var dialog in state.Conversations.Values)
        {
            if (dialog is not { IsDeleted: false, PeerId: var peer }) continue;
            yield return new HistoryChange(peer, Dialog: new HistoryDialog(dialog.DisplayName, dialog.PeerProfileKey,
                dialog.PendingIdentity is null ? dialog.VerifiedFingerprint : null, dialog.Muted, dialog.MuteRevision,
                dialog.MuteDeviceId));

            foreach (var id in dialog.ReadMessageIds ?? []) yield return new HistoryChange(peer, Read: id);
            foreach (var operation in dialog.Operations)
            {
                // A delete is sufficient to suppress every old version, including a late original.
                if (operation.Kind is DirectOperationKind.Message or DirectOperationKind.Edit &&
                    operation.Value.Length == 0) continue;
                HistoryReceipt? receipt = null;
                if (operation.AuthorId == owner && outgoing.TryGetValue((peer, operation.OperationId), out var sent))
                {
                    // Only admitted mutations enter Operations. A later refusal must travel with the change,
                    // including a tombstone whose next delivery attempt is not yet confirmed.
                    if (sent is { Status: DirectMessageDeliveryStatus.Unknown, IsMutation: false }) continue;
                    if (sent.Status != DirectMessageDeliveryStatus.Unknown &&
                        (operation.Kind == DirectOperationKind.Message || sent.IsMutation))
                        receipt = new HistoryReceipt(sent.Request.EnvelopeId, sent.Status,
                            sent.ExpiresAtUtc ?? sent.FirstAttemptUtc.AddDays(7));
                }
                yield return new HistoryChange(peer, Operation: operation, Receipt: receipt);
            }

            foreach (var file in dialog.Files ?? [])
                yield return new HistoryChange(peer, File: file with { LocalPath = null });
        }
    }

    private bool IsValid(Guid owner)
    {
        if (PeerId == owner || PeerId == Guid.Empty ||
            (Dialog is null ? 0 : 1) + (Operation is null ? 0 : 1) + (File is null ? 0 : 1) +
            (Read.HasValue ? 1 : 0) != 1) return false;
        if (Receipt is not null &&
            (Operation is not
            {
                Kind: DirectOperationKind.Message or DirectOperationKind.Edit or
                DirectOperationKind.Reaction or DirectOperationKind.Delete
            } || Operation.AuthorId != owner ||
             Receipt.EnvelopeId == Guid.Empty || Receipt.ExpiresAt <= DateTimeOffset.MinValue.AddDays(7) ||
             Receipt.Status is not (DirectMessageDeliveryStatus.Queued or DirectMessageDeliveryStatus.Delivered or
                 DirectMessageDeliveryStatus.Expired or DirectMessageDeliveryStatus.Rejected))) return false;
        // Missed calls are local observations of an expired invitation shared only with the user's own devices.
        switch (Operation)
        {
            case { Kind: DirectOperationKind.MissedCall }:
                return Operation.AuthorId == PeerId && Operation.OperationId == Operation.MessageId &&
                       Operation.MessageId != Guid.Empty && Operation.CreatedUtc != default &&
                       Operation is { Value: "", LogicalTime: > 0 and < long.MaxValue, ReplyToMessageId: null, ReadIds: null };
            case not null:
                return (Operation.AuthorId == owner || Operation.AuthorId == PeerId) &&
                       Operation.LogicalTime > 0 && DirectConversationHistory.IsValid(Operation, Operation.AuthorId);
        }
        if (File is not null)
            return File.TransferId != Guid.Empty && File.LocalPath is null && File.FileSize >= 0 &&
                   File.SavedUtc != default && File.FileName is { Length: > 0 and <= 255 } &&
                   File.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && File.FileName is not "." and not ".." &&
                   File.AcceptedDeviceName is not { Length: > 256 } && Enum.IsDefined(File.Result) &&
                   File.Result >= DirectFileState.Completed;
        if (Dialog is not null)
            return Dialog is
            {
                Name.Length: > 0 and <= 512, PeerKey: not { Length: > 256 },
                VerifiedFingerprint: null or { Length: 64 }, Revision: >= 0 and < long.MaxValue
            } && (Dialog.Revision == 0 || Dialog.DeviceId != Guid.Empty);
        return Read != Guid.Empty;
    }

    internal static DirectInboxState Merge(DirectInboxState state, Guid instance, Guid owner,
        IReadOnlyList<HistoryChange> changes)
    {
        if (changes.Any(item => !item.IsValid(owner))) throw new InvalidDataException();
        var dialogs = new Dictionary<Guid, DirectConversation>(state.Conversations);
        List<DirectOutgoing>? outbox = null;
        var modified = false;
        foreach (var (peer, metadata, operation, receipt, savedFile, readId) in changes)
        {
            var current = dialogs.GetValueOrDefault(peer) ?? DirectConversation.New(peer, peer.ToString("N"));
            var next = current;
            if (metadata is not null)
            {
                // Existing local pin and a pending re-verification (notably after ZIP restore) always win.
                if (!dialogs.ContainsKey(peer) || current.PeerProfileKey is null && metadata.PeerKey is not null)
                {
                    var verified = state.ProfilePublicKey is { } ownKey && metadata.PeerKey is { } peerKey &&
                                   DirectDeviceIdentity.Fingerprint(instance, owner, ownKey, peer, peerKey) ==
                                   metadata.VerifiedFingerprint;
                    next = current with
                    {
                        DisplayName = metadata.Name,
                        PeerProfileKey = metadata.PeerKey,
                        VerifiedFingerprint = verified ? metadata.VerifiedFingerprint : null
                    };
                }
                if ((metadata.Revision, metadata.DeviceId).CompareTo((current.MuteRevision, current.MuteDeviceId)) > 0)
                    next = next with
                    {
                        Muted = metadata.Muted,
                        MuteRevision = metadata.Revision,
                        MuteDeviceId = metadata.DeviceId
                    };
            }
            else if (readId is { } read)
            {
                if (current.ClearedMessageIds?.Contains(read) == true || current.ReadMessageIds?.Contains(read) == true)
                    continue;
                var wasUnread = DirectConversationHistory.GetUnreadMessageIds(current)?.Contains(read) == true;
                next = current with
                {
                    ReadMessageIds = (Guid[])[.. current.ReadMessageIds ?? [], read],
                    Unread = wasUnread ? current.Unread - 1 : current.Unread
                };
            }
            else if (savedFile is { } file)
            {
                if (current.ClearedMessageIds?.Contains(file.TransferId) == true) continue;
                var files = current.Files ?? [];
                var existing = files.FirstOrDefault(item => item.TransferId == file.TransferId);
                if (existing is not null &&
                    (existing.LocalPath is not null || FileOrder(existing).CompareTo(FileOrder(file)) >= 0)) continue;
                next = current with
                {
                    Files = (DirectMessageSavedFile[])[.. files.Where(item => item.TransferId != file.TransferId), file],
                    IsDeleted = false
                };
            }
            else if (operation is { } op)
            {
                if (op.Kind != DirectOperationKind.Read && current.ClearedMessageIds?.Contains(op.MessageId) == true)
                    continue;
                next = DirectConversationHistory.Apply(current, op, op.AuthorId != owner);
                if (op.AuthorId == owner && op.Kind == DirectOperationKind.Delete)
                    outbox = [.. DirectMessageInbox.RedactOutgoing(outbox ?? state.Outbox, peer, op.MessageId)];
                if (receipt is not null &&
                    (op.Kind == DirectOperationKind.Delete || next.SearchIndex?.ContainsKey(op.MessageId) == true) &&
                    next.Operations.Any(item => item.OperationId == op.OperationId && item.AuthorId == owner))
                {
                    outbox ??= [.. state.Outbox];
                    var index = outbox.FindIndex(item => item.PeerId == peer && item.Operation.OperationId == op.OperationId);
                    if (index < 0)
                        outbox.Add(new DirectOutgoing(peer, op,
                            new SendDirectMessageRequest(state.InboxId, peer, receipt.EnvelopeId, []),
                            receipt.ExpiresAt.AddDays(-7), receipt.Status, receipt.ExpiresAt));
                    else if (op.Kind == DirectOperationKind.Delete && outbox[index].ExpectedPeerKey is null &&
                             outbox[index].Request.EnvelopeId != receipt.EnvelopeId &&
                             receipt.ExpiresAt > outbox[index].ExpiresAtUtc)
                        outbox[index] = new DirectOutgoing(peer, op,
                            new SendDirectMessageRequest(state.InboxId, peer, receipt.EnvelopeId, []),
                            receipt.ExpiresAt.AddDays(-7), receipt.Status, receipt.ExpiresAt);
                    else if (outbox[index].Request.EnvelopeId == receipt.EnvelopeId &&
                             DeliveryOrder(receipt.Status) > DeliveryOrder(outbox[index].Status))
                        outbox[index] = outbox[index] with
                        {
                            Status = receipt.Status,
                            ResultUnknown = false,
                            ExpiresAtUtc = receipt.ExpiresAt,
                            Request = outbox[index].Request with { Copies = [] }
                        };
                }
            }

            if (next == current && dialogs.ContainsKey(peer)) continue;

            dialogs[peer] = next;
            modified = true;
        }

        if (outbox is not null && outbox.SequenceEqual(state.Outbox)) outbox = null;
        if (!modified && outbox is null) return state;
        return state with { Conversations = dialogs, Outbox = outbox ?? state.Outbox };
    }

    private static int DeliveryOrder(DirectMessageDeliveryStatus value) => value switch
    {
        DirectMessageDeliveryStatus.Delivered => 4,
        DirectMessageDeliveryStatus.Expired => 3,
        DirectMessageDeliveryStatus.Rejected => 2,
        DirectMessageDeliveryStatus.Queued => 1,
        _ => 0
    };

    private static (bool Saved, int State, long Ticks) FileOrder(DirectMessageSavedFile file) =>
        (file.Result == DirectFileState.Completed, (int)file.Result, file.SavedUtc.UtcTicks);
}
