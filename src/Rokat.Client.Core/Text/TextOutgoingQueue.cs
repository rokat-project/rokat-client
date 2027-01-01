namespace Rokat.Client.Core.Text;

/// <summary>Tracks submitted messages in memory until the server confirms its idempotent command.</summary>
public sealed class TextOutgoingQueue
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, OutgoingMessage> _items = new();
    private long _order;

    public TextOutgoingItem Enqueue(TextContextKey context, Guid channelId, string? content,
        Guid? clientMessageId = null,
        Guid? replyToMessageId = null, IReadOnlyList<Guid>? attachmentIds = null, ReplyPreviewDto? replyPreview = null)
    {
        var message = OutgoingMessage.Create(context, channelId, clientMessageId ?? Guid.NewGuid(), content,
            replyToMessageId, attachmentIds, Interlocked.Increment(ref _order), DateTimeOffset.UtcNow, replyPreview);
        var existing = _items.GetOrAdd(message.Snapshot.ClientMessageId, message);
        return !existing.HasSameCommand(message)
            ? throw new InvalidOperationException("The message id belongs to a different command.")
            : existing.Snapshot;
    }

    public IReadOnlyList<TextOutgoingItem> Get(TextContextKey context, Guid channelId)
    {
        return (TextOutgoingItem[])[.. _items.Values.Select(message => message.Snapshot)
            .Where(item => MatchesScope(item, context, channelId)).OrderBy(item => item.Order)];
    }

    /// <summary>Finds the oldest queued command without sorting or materializing the other pending states.</summary>
    public TextOutgoingItem? GetNextQueued(TextContextKey context) => GetNextQueued(context, null);

    internal TextOutgoingItem? GetNextQueued(TextContextKey context, Guid? channelId)
    {
        TextOutgoingItem? next = null;
        foreach (var pair in _items)
        {
            var item = pair.Value.Snapshot;
            if (item.Context == context && item.State == TextOutgoingState.Queued &&
                (channelId is null || item.ChannelId == channelId) &&
                (next is null || item.Order < next.Order)) next = item;
        }

        return next;
    }

    internal Guid[] QueuedChannels(TextContextKey context) =>
        [.. _items.Values.Select(message => message.Snapshot)
            .Where(item => item.Context == context && item.State == TextOutgoingState.Queued)
            .OrderBy(item => item.Order).Select(item => item.ChannelId).Distinct()];

    public bool MarkSending(Guid clientMessageId)
    {
        return Update(clientMessageId, message => message.BeginSending());
    }

    public bool MarkConfirmed(Guid clientMessageId)
    {
        return _items.TryRemove(clientMessageId, out _);
    }

    internal bool IsSending(TextOutgoingItem item) =>
        _items.TryGetValue(item.ClientMessageId, out var current) &&
        current.Snapshot.RequestId == item.RequestId && current.Snapshot.State == TextOutgoingState.Sending;

    /// <summary>Reconciles committed messages before history eviction, including replay and delayed snapshots.</summary>
    internal void Reconcile(TextContextKey context, Guid userId, MessageDto message)
    {
        if (message.AuthorId == userId)
        {
            while (_items.TryGetValue(message.ClientMessageId, out var item) &&
                   MatchesScope(item.Snapshot, context, message.ChannelId))
                if (_items.TryRemove(new KeyValuePair<Guid, OutgoingMessage>(message.ClientMessageId, item))) break;
        }

        if (_items.IsEmpty) return;
        foreach (var (id, pending) in _items)
            if (pending.Snapshot.ReplyToMessageId == message.MessageId)
                Update(id, current => MatchesScope(current.Snapshot, context, message.ChannelId)
                    ? current.RefreshReply(message)
                    : null);
    }

    /// <summary>Drops derived quotes when access or the authoritative history changes, retaining retry commands.</summary>
    internal void ClearReplyPreviews(TextContextKey context, Guid channelId)
    {
        foreach (var (id, pending) in _items)
            if (pending.Snapshot.ReplyPreview is not null && MatchesScope(pending.Snapshot, context, channelId))
                Update(id, current => MatchesScope(current.Snapshot, context, channelId)
                    ? current.ClearReplyPreview()
                    : null);
    }

    public bool MarkFailed(Guid clientMessageId, string? failureCode = null, string? explanation = null,
        DateTimeOffset? restrictedUntil = null)
    {
        return Update(clientMessageId, message => message.Fail(failureCode, explanation, restrictedUntil));
    }

    public bool Retry(Guid clientMessageId)
    {
        return Update(clientMessageId, message => message.Retry());
    }

    internal bool Retry(TextContextKey context, Guid channelId, Guid clientMessageId)
    {
        return Update(clientMessageId, message =>
            MatchesScope(message.Snapshot, context, channelId) ? message.Retry() : null);
    }

    public bool Discard(Guid clientMessageId)
    {
        return _items.TryGetValue(clientMessageId, out var item) && TryDiscard(clientMessageId, item);
    }

    internal bool Discard(TextContextKey context, Guid channelId, Guid clientMessageId)
    {
        return _items.TryGetValue(clientMessageId, out var item) && MatchesScope(item.Snapshot, context, channelId) &&
               TryDiscard(clientMessageId, item);
    }

    private bool TryDiscard(Guid clientMessageId, OutgoingMessage item)
    {
        if (!item.CanDiscard) return false;
        return ((ICollection<KeyValuePair<Guid, OutgoingMessage>>)_items).Remove(
            new KeyValuePair<Guid, OutgoingMessage>(clientMessageId, item));
    }

    private static bool MatchesScope(TextOutgoingItem item, TextContextKey context, Guid channelId)
    {
        return item.Context == context && item.ChannelId == channelId;
    }

    private bool Update(Guid id, Func<OutgoingMessage, OutgoingMessage?> transition)
    {
        while (_items.TryGetValue(id, out var item))
        {
            var updated = transition(item);
            if (updated is null) return false;
            if (_items.TryUpdate(id, updated, item)) return true;
        }

        return false;
    }
}

public enum TextOutgoingState
{
    Queued,
    Sending,
    Failed
}

public sealed record TextOutgoingItem(
    TextContextKey Context,
    Guid ChannelId,
    Guid ClientMessageId,
    string Content,
    TextOutgoingState State,
    Guid? ReplyToMessageId = null,
    IReadOnlyList<Guid>? AttachmentIds = null,
    long Order = 0,
    DateTimeOffset CreatedAt = default,
    ReplyPreviewDto? ReplyPreview = null,
    string? FailureCode = null,
    string? FailureExplanation = null,
    DateTimeOffset? RestrictedUntil = null)
{
    internal Guid RequestId { get; init; }
}
