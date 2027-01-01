using Rokat.Client.Core.Text;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Applies authenticated operations and projects the locally searchable history.</summary>
internal static class DirectConversationHistory
{
    public const int MaximumTextLength = 4_000;
    private const long LastLogicalTime = long.MaxValue - 1;

    // Keep existing histories usable even when a peer has already reached the last wire value.
    internal static long AdvanceLogicalTime(long current) =>
        current >= LastLogicalTime ? LastLogicalTime : current + 1;

    /// <summary>Keeps edits ordered after the author's observed operations when no larger counter exists.</summary>
    internal static DateTimeOffset CreationTime(DirectConversation conversation, IReadOnlyList<DirectOutgoing> outbox,
        Guid authorId, long logicalTime, DateTimeOffset localTime)
    {
        if (logicalTime != LastLogicalTime) return localTime;
        // A sibling device may have a faster clock. Never let a peer set our local wall clock.
        var latest = conversation.Operations
            .Concat(outbox.Where(item => item.PeerId == conversation.PeerId).Select(item => item.Operation))
            .Where(item => item.AuthorId == authorId && item.LogicalTime == LastLogicalTime)
            .Select(item => item.CreatedUtc.UtcTicks).DefaultIfEmpty().Max();
        return localTime.UtcTicks > latest ? localTime :
            new DateTimeOffset(Math.Min(latest + 1, DateTimeOffset.MaxValue.UtcTicks), TimeSpan.Zero);
    }

    public static bool IsValid(DirectOperation operation, Guid sender) =>
        operation.OperationId != Guid.Empty && operation.MessageId != Guid.Empty && operation.AuthorId == sender &&
        operation.CreatedUtc != default && operation.LogicalTime is >= 0 and <= LastLogicalTime &&
        (operation.ReplyToMessageId is null || operation.Kind == DirectOperationKind.Message &&
            operation.ReplyToMessageId != Guid.Empty && operation.ReplyToMessageId != operation.MessageId) &&
        (operation.ReadIds is null || operation.Kind == DirectOperationKind.Read) &&
        operation.Value is not null && operation.Kind switch
        {
            DirectOperationKind.Message or DirectOperationKind.Edit =>
                operation.Value.Length <= MaximumTextLength && !string.IsNullOrWhiteSpace(operation.Value),
            DirectOperationKind.Delete => operation.Value.Length == 0,
            DirectOperationKind.Reaction => EmojiPickerPolicy.IsSelectable(operation.Value),
            DirectOperationKind.Read => operation.Value.Length == 0 && operation.ReadIds is { Length: > 0 and <= 128 } ids &&
                                        ids[0] == operation.MessageId && !ids.Contains(Guid.Empty),
            _ => false
        };

    /// <summary>Includes pending clicks in the next toggle without displaying a mutation before admission.</summary>
    internal static bool NextReactionPresent(DirectConversation conversation, IReadOnlyList<DirectOutgoing> outbox,
        Guid authorId, Guid messageId, string emoji)
    {
        var latest = conversation.Operations
            .Concat(outbox.Where(item => item.PeerId == conversation.PeerId &&
                                         item is { Status: DirectMessageDeliveryStatus.Unknown, ResultUnknown: false })
                .Select(item => item.Operation))
            .Where(item => item.Kind == DirectOperationKind.Reaction && item.AuthorId == authorId &&
                           item.MessageId == messageId && item.Value == emoji)
            .MaxBy(EditOrder);
        return latest is null || !latest.ReactionPresent;
    }

    public static DirectConversation Apply(DirectConversation conversation, DirectOperation operation, bool unread)
    {
        if (conversation.ClearedMessageIds is { Count: > 0 } cleared &&
            (operation.Kind == DirectOperationKind.Read ? operation.ReadIds?.All(cleared.Contains) == true :
                cleared.Contains(operation.MessageId))) return conversation;

        var operations = conversation.Operations;
        var isMessage = operation.Kind == DirectOperationKind.Message;
        var missed = operation.Kind == DirectOperationKind.MissedCall;
        var deleted = false;
        DirectOperation? original = null;
        DirectOperation? latestEdit = null;
        foreach (var item in operations)
        {
            if (item.AuthorId == operation.AuthorId && item.OperationId == operation.OperationId) return conversation;
            if (item.MessageId != operation.MessageId) continue;
            if (item.Kind == DirectOperationKind.MissedCall ||
                (missed || isMessage) && item.Kind == DirectOperationKind.Message) return conversation;
            if (item.AuthorId != operation.AuthorId) continue;
            switch (item)
            {
                case { Kind: DirectOperationKind.Message }:
                    original ??= item;
                    break;
                case { Kind: DirectOperationKind.Delete }:
                    deleted = true;
                    break;
                case { Kind: DirectOperationKind.Edit }
                    when operation.Kind is not (DirectOperationKind.Delete or DirectOperationKind.Reaction):
                    latestEdit = PreferLaterEdit(latestEdit, item);
                    break;
            }
        }

        if (deleted && operation.Kind is DirectOperationKind.Message or DirectOperationKind.Edit)
            operation = operation with { Value = string.Empty };
        if (isMessage) original = operation;

        var amended = new DirectOperation[operations.Count + 1];
        var redact = operation.Kind == DirectOperationKind.Delete;
        for (var index = 0; index < operations.Count; index++)
        {
            var item = operations[index];
            amended[index] = redact && SameMessage(item) &&
                item.Kind is DirectOperationKind.Message or DirectOperationKind.Edit
                ? item with { Value = string.Empty }
                : item;
        }

        amended[^1] = operation;
        var unreadCount = conversation.Unread;
        if (unread && !deleted)
        {
            if (isMessage && conversation.ReadMessageIds?.Contains(operation.MessageId) != true)
                unreadCount = checked(unreadCount + 1);
            else if (redact && original is not null &&
                     GetUnreadMessageIds(conversation)?.Contains(original.MessageId) == true) unreadCount--;
        }

        var updated = conversation with
        {
            Operations = amended,
            IsDeleted = conversation.IsDeleted && !missed && (!isMessage || deleted),
            Unread = unreadCount
        };
        if (operation.Kind is DirectOperationKind.Reaction or DirectOperationKind.Read || original is null) return updated;
        var searchIndex = conversation.SearchIndex is { } previous ? new Dictionary<Guid, string>(previous) : [];
        if (deleted || operation.Kind == DirectOperationKind.Delete) searchIndex.Remove(operation.MessageId);
        else
        {
            if (operation.Kind == DirectOperationKind.Edit) latestEdit = PreferLaterEdit(latestEdit, operation);
            var edit = latestEdit is not null && IsAfter(latestEdit, original) ? latestEdit : null;
            searchIndex[operation.MessageId] = SafeMarkdownRenderer.ToPlainText(edit?.Value ?? original.Value);
        }
        return updated with { SearchIndex = searchIndex };

        bool SameMessage(DirectOperation item) => item.MessageId == operation.MessageId &&
                                                  item.AuthorId == operation.AuthorId;
    }

    public static DirectMessageHistorySnapshot Capture(DirectConversation? conversation,
        IReadOnlyList<DirectOutgoing> outbox, Guid localUserId)
    {
        if (conversation is not { IsDeleted: false }) return default;
        var delivery = outbox.Where(item => item.PeerId == conversation.PeerId &&
                                            (item.Operation.Kind == DirectOperationKind.Message || item.IsMutation))
            .Select(item => new DirectMessageDelivery(item.Operation.MessageId, item.Status, item.ResultUnknown,
                item.Operation.Kind, item.Operation.LogicalTime, item.Operation.OperationId, item.Operation.CreatedUtc))
            .ToArray();
        return new DirectMessageHistorySnapshot(conversation.Operations, conversation.SearchIndex, delivery, localUserId)
        {
            UnreadConversation = conversation.Unread > 0 ? conversation : null
        };
    }

    internal static IReadOnlySet<Guid>? GetUnreadMessageIds(DirectConversation? conversation)
    {
        if (conversation is not { Unread: > 0 }) return null;

        var read = (conversation.ReadMessageIds ?? []).ToHashSet();
        var unread = new HashSet<Guid>();
        // The counter tracks receipt order, which can differ from the displayed logical order.
        for (var index = conversation.Operations.Count - 1;
             index >= 0 && unread.Count < conversation.Unread; index--)
        {
            var operation = conversation.Operations[index];
            if (operation.Kind == DirectOperationKind.Message && operation.AuthorId == conversation.PeerId &&
                operation.Value.Length > 0 && !read.Contains(operation.MessageId))
                unread.Add(operation.MessageId);
        }

        return unread;
    }

    internal static Guid[] UnreadThrough(DirectConversation conversation, Guid messageId)
    {
        if (GetUnreadMessageIds(conversation) is not { } unread) return [];
        // A second device may already have read the quoted message while the user was typing.
        var target = conversation.Operations.FirstOrDefault(item => item.MessageId == messageId &&
            item.Kind == DirectOperationKind.Message && item.AuthorId == conversation.PeerId && item.Value.Length > 0);
        if (target is null) return [];
        var boundary = EditOrder(target);
        return [.. conversation.Operations.Where(item => item.Kind == DirectOperationKind.Message &&
                unread.Contains(item.MessageId) && EditOrder(item).CompareTo(boundary) <= 0)
            .OrderBy(EditOrder).Select(item => item.MessageId)];
    }

    public static IReadOnlyList<DirectChatMessage> Project(DirectMessageHistorySnapshot history, string search)
    {
        if (history.Operations is not { } messages) return [];
        var operations = messages.ToLookup(item => item.MessageId);
        var statuses = history.Delivery.Where(item => item.Kind == DirectOperationKind.Message)
            .ToDictionary(item => item.MessageId);
        var changesByMessage = history.Delivery.Where(item => item.Kind != DirectOperationKind.Message)
            .GroupBy(item => (item.MessageId, item.Kind))
            .Select(group => group.MaxBy(DeliveryOrder))
            .Where(item => item.ResultUnknown || item.Status is DirectMessageDeliveryStatus.Unknown or DirectMessageDeliveryStatus.Queued or
                DirectMessageDeliveryStatus.Rejected or DirectMessageDeliveryStatus.Expired)
            .GroupBy(item => item.MessageId)
            .ToDictionary(group => group.Key, group => group.MaxBy(DeliveryOrder));
        var read = messages.Where(item => item.Kind == DirectOperationKind.Read && item.AuthorId != history.LocalUserId)
            .SelectMany(item => item.ReadIds ?? []).ToHashSet();
        var result = new List<DirectChatMessage>();
        foreach (var message in messages.Where(item =>
                     item.Kind is DirectOperationKind.Message or DirectOperationKind.MissedCall).OrderBy(EditOrder))
        {
            if (message.Kind == DirectOperationKind.MissedCall)
            {
                if (search.Length == 0)
                    result.Add(new DirectChatMessage(message.MessageId, "", false, message.CreatedUtc, false,
                        DirectMessageDeliveryStatus.Unknown, [], false, IsMissedCall: true));
                continue;
            }
            DirectOperation? edit = null;
            List<DirectOperation>? reactionChanges = null;
            var deleted = false;
            foreach (var operation in operations[message.MessageId])
            {
                if (operation.Kind == DirectOperationKind.Reaction)
                {
                    (reactionChanges ??= []).Add(operation);
                    continue;
                }

                if (operation.AuthorId != message.AuthorId) continue;
                if (operation.Kind == DirectOperationKind.Delete)
                {
                    deleted = true;
                    break;
                }

                if (operation.Kind == DirectOperationKind.Edit && IsAfter(operation, message))
                    edit = PreferLaterEdit(edit, operation);
            }

            var change = changesByMessage.TryGetValue(message.MessageId, out var latest)
                ? (DirectMessageDelivery?)latest : null;
            var pending = change is { Status: DirectMessageDeliveryStatus.Unknown or DirectMessageDeliveryStatus.Queued, ResultUnknown: false };
            if (deleted)
            {
                if (search.Length == 0 && change is { Kind: DirectOperationKind.Delete, Status: not DirectMessageDeliveryStatus.Queued })
                    result.Add(new DirectChatMessage(message.MessageId, "", true, message.CreatedUtc, false,
                        change.Value.Status, [], change.Value.ResultUnknown, Change: change.Value.Kind,
                        ChangePending: pending));
                continue;
            }
            var text = edit?.Value ?? message.Value;
            if (search.Length > 0 && !(history.SearchIndex?.GetValueOrDefault(message.MessageId) ??
                    SafeMarkdownRenderer.ToPlainText(text)).Contains(search, StringComparison.CurrentCultureIgnoreCase)) continue;
            DirectChatReaction[] reactions = reactionChanges is null ? [] : [.. reactionChanges
                .GroupBy(operation => (operation.AuthorId, operation.Value))
                .Select(group => group.MaxBy(EditOrder)!)
                .Where(operation => operation.ReactionPresent).GroupBy(operation => operation.Value)
                .OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => new DirectChatReaction(group.Key, group.Count(),
                    group.Any(operation => operation.AuthorId == history.LocalUserId)))];
            var own = message.AuthorId == history.LocalUserId;
            DirectMessageDelivery? outgoing = own && statuses.TryGetValue(message.MessageId, out var delivery)
                ? delivery : null;
            var status = own && read.Contains(message.MessageId) ? DirectMessageDeliveryStatus.Read :
                outgoing?.Status ?? (own ? DirectMessageDeliveryStatus.Queued : DirectMessageDeliveryStatus.Delivered);
            result.Add(new DirectChatMessage(message.MessageId, text, own, message.CreatedUtc, edit is not null,
                status, reactions, outgoing?.ResultUnknown == true, message.ReplyToMessageId,
                Change: change?.Kind, ChangePending: pending));
        }
        return result;
    }

    private static bool IsAfter(DirectOperation edit, DirectOperation original) =>
        edit.LogicalTime > original.LogicalTime ||
        edit.LogicalTime == original.LogicalTime && (edit.LogicalTime > 0 || edit.CreatedUtc >= original.CreatedUtc);

    private static DirectOperation PreferLaterEdit(DirectOperation? latest, DirectOperation candidate) =>
        latest is null || EditOrder(candidate).CompareTo(EditOrder(latest)) > 0 ? candidate : latest;

    // At saturation the sender's monotonic creation time still orders successive edits and reactions.
    // For ordinary concurrent operations preserve the established operation-ID tie break.
    private static (long Clock, long SaturatedTicks, Guid OperationId) EditOrder(DirectOperation operation) =>
        (operation.LogicalTime == 0 ? operation.CreatedUtc.UtcTicks : operation.LogicalTime,
            operation.LogicalTime == LastLogicalTime ? operation.CreatedUtc.UtcTicks : 0, operation.OperationId);

    private static (long Clock, long SaturatedTicks, Guid OperationId) DeliveryOrder(DirectMessageDelivery delivery) =>
        (delivery.LogicalTime, delivery.LogicalTime == LastLogicalTime ? delivery.CreatedUtc.UtcTicks : 0,
            delivery.OperationId);
}
