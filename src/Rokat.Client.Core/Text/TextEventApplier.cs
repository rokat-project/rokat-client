namespace Rokat.Client.Core.Text;

/// <summary>Applies channel events in sequence order while retaining tombstones and rejecting duplicates.</summary>
public sealed partial class TextEventApplier : IDisposable
{
    private readonly Guid _userId;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, long> _sequences = new();
    private readonly Dictionary<Guid, SortedDictionary<long, ChannelEventDto>> _gaps = new();
    private readonly Dictionary<Guid, SortedDictionary<long, MessageDto>> _messages = new();
    private readonly Dictionary<Guid, IReadOnlyList<MessageDto>> _messageSnapshots = new();
    private readonly Dictionary<Guid, Dictionary<Guid, MessageReactionState>> _reactionStates = new();
    private readonly Dictionary<Guid, long> _scopeRevisions = [];
    private long _revision;

    private void MarkChanged(Guid scope) => _scopeRevisions[scope] = ++_revision;
    internal event Action<ChannelEventDto>? EventApplied;
    internal event Action<MessageDto>? MessageStored;

    public TextEventApplier(Guid userId, string? historyDirectory = null)
    {
        if (userId == Guid.Empty) throw new ArgumentException("A user identifier is required.", nameof(userId));
        _userId = userId;
        _archive = new TextSessionHistoryStore(historyDirectory);
    }

    public bool TryApply(ChannelEventDto @event)
    {
        lock (_gate)
        {
            ArgumentNullException.ThrowIfNull(@event);
            MarkChanged(@event.ScopeId);
            if (@event.ScopeSequence < 1) return false;
            var isMessageEvent = @event.Type is ChannelEventType.MessageCreated or ChannelEventType.MessageEdited
                or ChannelEventType.MessageDeleted;
            var isReactionEvent = @event.Type is ChannelEventType.ReactionAdded or ChannelEventType.ReactionRemoved;
            if (isMessageEvent && (@event.Message is null || @event.Message.ChannelId != @event.ScopeId)) return false;
            if (isReactionEvent && !TextReactionPolicy.IsValidEvent(@event.Reaction)) return false;
            if (!isMessageEvent && !isReactionEvent && @event.Type is not (ChannelEventType.ChannelChanged
                    or ChannelEventType.PermissionChanged
                    or ChannelEventType.PollChanged or ChannelEventType.PinsChanged
                    or ChannelEventType.ForumChanged)) return false;
            var current = GetAppliedSequence(@event.ScopeId);
            if (@event.ScopeSequence <= current) return false;
            if (@event.ScopeSequence != current + 1)
            {
                if (!_gaps.TryGetValue(@event.ScopeId, out var pending))
                    _gaps[@event.ScopeId] = pending = new SortedDictionary<long, ChannelEventDto>();
                pending[@event.ScopeSequence] = @event;
                return false;
            }

            ApplyContiguous(@event);
            return true;
        }
    }

    public long GetAppliedSequence(Guid scopeId)
    {
        lock (_gate)
        {
            return _sequences.GetValueOrDefault(scopeId);
        }
    }

    public IReadOnlyList<MessageDto> GetMessages(Guid scopeId)
    {
        lock (_gate)
        {
            if (!_messages.TryGetValue(scopeId, out var messages)) return [];
            if (!_messageSnapshots.TryGetValue(scopeId, out var snapshot))
                _messageSnapshots[scopeId] = snapshot = Array.AsReadOnly([.. messages.Values]);
            return snapshot;
        }
    }

    /// <summary>Accepts an idempotent duplicate, but never reassigns a known row or sequence to another command.</summary>
    internal bool TryStoreConfirmation(MessageDto message)
    {
        lock (_gate)
        {
            if (_archive.HasSequenceConflict(message) ||
                _messages.TryGetValue(message.ChannelId, out var messages) &&
                messages.TryGetValue(message.Sequence, out var row) && row.MessageId != message.MessageId)
                return false;
            var known = FindMessage(message.ChannelId, message.MessageId);
            if (known is not null && (known.Sequence != message.Sequence || known.AuthorId != message.AuthorId ||
                                      known.ClientMessageId != message.ClientMessageId))
                return false;
            return ReplaceMessage(message) || known is not null;
        }
    }

    /// <summary>Replaces a committed message snapshot without changing the event cursor.</summary>
    public bool ReplaceMessage(MessageDto message, long? reactionSequence = null, bool materialize = true)
    {
        lock (_gate)
        {
            ArgumentNullException.ThrowIfNull(message);
            MarkChanged(message.ChannelId);
            if (message.ChannelId == Guid.Empty || message.Sequence < 1) return false;
            var messages = _messages.TryGetValue(message.ChannelId, out var existing)
                ? existing
                : _messages[message.ChannelId] = new SortedDictionary<long, MessageDto>();
            var wasMaterialized = messages.TryGetValue(message.Sequence, out var current);
            var archived = _archive.Read(message.ChannelId, message.MessageId);
            current ??= archived?.Message;
            if (current is not null && current.MessageId != message.MessageId) return false;

            var merged = MergeMessage(current, message, archived?.Reactions, reactionSequence);
            if (merged == current && (wasMaterialized || !materialize))
            {
                if (!wasMaterialized) PersistColdMessage(merged, archived);
                return false;
            }

            if (current is null || wasMaterialized || materialize)
            {
                messages[message.Sequence] = merged;
                GetMessageIndex(message.ChannelId)[message.MessageId] = message.Sequence;
            }
            else
            {
                PersistColdMessage(merged, archived);
            }

            _messageSnapshots.Remove(message.ChannelId);
            if (merged.IsDeleted || (merged.Version > 1 && merged.Version > (current?.Version ?? 0)))
                RefreshReplyPreviews(merged);
            MessageStored?.Invoke(merged);
            return true;
        }
    }

    /// <summary>Replaces only a message's reaction aggregate after a mutation response.</summary>
    public bool ReplaceReactionSnapshot(Guid scopeId, Guid messageId, IReadOnlyList<ReactionSummaryDto> reactions,
        long sequence)
    {
        lock (_gate)
        {
            MarkChanged(scopeId);
            if (scopeId == Guid.Empty || messageId == Guid.Empty || sequence < 0 || reactions is null ||
                reactions.Any(item => string.IsNullOrWhiteSpace(item.Emoji) || item.Count < 0)) return false;
            var state = GetReactionState(scopeId, messageId);
            state.ApplySnapshot(reactions, sequence);
            if (!_messages.TryGetValue(scopeId, out var messages)) return false;
            var current = FindMessage(scopeId, messageId);
            if (current is null || current.IsDeleted)
            {
                PersistColdReactions(scopeId, messageId);
                return false;
            }

            var updated = current with { Reactions = state.Project(current.Reactions) };
            if (messages.ContainsKey(current.Sequence)) messages[current.Sequence] = updated;
            else PersistColdMessage(updated);
            _messageSnapshots.Remove(scopeId);
            return true;
        }
    }

    public void ReplaceHistory(Guid scopeId, IReadOnlyList<MessageDto> messages, long sequence,
        IReadOnlyDictionary<Guid, long>? reactionSequences = null)
    {
        lock (_gate)
        {
            MarkChanged(scopeId);
            if (scopeId == Guid.Empty || sequence < 0) throw new ArgumentOutOfRangeException(nameof(sequence));
            var replacement = new SortedDictionary<long, MessageDto>();
            _messages.TryGetValue(scopeId, out var previous);
            var previousById = new Dictionary<Guid, MessageDto>(previous?.Count ?? 0);
            if (previous is not null)
                foreach (var message in previous.Values)
                    previousById.TryAdd(message.MessageId, message);
            foreach (var message in messages)
            {
                if (message.ChannelId != scopeId || message.Sequence <= 0) continue;
                var archived = _archive.Read(scopeId, message.MessageId);
                replacement[message.Sequence] = MergeMessage(
                    previousById.GetValueOrDefault(message.MessageId) ?? archived?.Message,
                    message, archived?.Reactions,
                    reactionSequences?.GetValueOrDefault(message.MessageId) ?? sequence);
            }

            if (previous is not null)
            {
                if (sequence < _sequences.GetValueOrDefault(scopeId))
                {
                    foreach (var pair in previous) replacement.TryAdd(pair.Key, pair.Value);
                }
                else
                {
                    foreach (var pair in previous.Where(pair => !replacement.ContainsKey(pair.Key)))
                        PersistColdMessage(pair.Value);
                }
            }
            _messages[scopeId] = replacement;
            _messageIds.Remove(scopeId);
            if (replacement.Count > 0)
            {
                var index = new Dictionary<Guid, long>(replacement.Count);
                foreach (var message in replacement.Values)
                {
                    index[message.MessageId] = message.Sequence;
                    if (message.IsDeleted) RememberDeletion(message);
                }
                _messageIds[scopeId] = index;
                // Resolve quotes after indexing the complete page, regardless of source order.
                foreach (var message in replacement.Values.Where(item => item.ReplyPreview is not null).ToArray())
                    replacement[message.Sequence] = RefreshKnownReply(message, includeArchive: false);
                foreach (var message in replacement.Values) MessageStored?.Invoke(message);
            }

            _messageSnapshots.Remove(scopeId);
            _sequences[scopeId] = Math.Max(sequence, _sequences.GetValueOrDefault(scopeId));
            if (!_gaps.TryGetValue(scopeId, out var gaps)) return;

            foreach (var covered in gaps.Keys.Where(value => value <= _sequences[scopeId]).ToArray())
                gaps.Remove(covered);
            if (gaps.TryGetValue(_sequences[scopeId] + 1, out var next)) ApplyContiguous(next);
            if (gaps.Count == 0) _gaps.Remove(scopeId);
        }
    }

    /// <summary>Drops materialized history while preserving live event sequence and gap tracking.</summary>
    public void ClearCachedMessages()
    {
        lock (_gate)
        {
            _messages.Clear();
            _messageSnapshots.Clear();
            _reactionStates.Clear();
            _messageIds.Clear();
            _deletedMessages.Clear();
            _scopeRevisions.Clear();
            _archive.Clear();
        }
    }

    public void ClearScope(Guid scopeId)
    {
        lock (_gate)
        {
            MarkChanged(scopeId);
            _sequences.Remove(scopeId);
            _messages.Remove(scopeId);
            _messageSnapshots.Remove(scopeId);
            _gaps.Remove(scopeId);
            _reactionStates.Remove(scopeId);
            _messageIds.Remove(scopeId);
            _deletedMessages.Remove(scopeId);
            _archive.Clear(scopeId);
        }
    }

    private void ApplyContiguous(ChannelEventDto @event)
    {
        while (true)
        {
            if (@event.Message is { } message && @event.Type != ChannelEventType.ForumChanged)
                ReplaceMessage(message, materialize: false);
            else if (@event.Type is ChannelEventType.ReactionAdded or ChannelEventType.ReactionRemoved)
                ApplyReaction(@event.ScopeId, @event.ScopeSequence, @event.Type == ChannelEventType.ReactionAdded,
                    @event.Reaction!);
            // A failed archive operation must leave both the cursor and the pending event replayable.
            _sequences[@event.ScopeId] = @event.ScopeSequence;
            if (_gaps.TryGetValue(@event.ScopeId, out var committed))
            {
                committed.Remove(@event.ScopeSequence);
                if (committed.Count == 0) _gaps.Remove(@event.ScopeId);
            }

            EventApplied?.Invoke(@event);

            if (!_gaps.TryGetValue(@event.ScopeId, out var pending) ||
                !pending.TryGetValue(@event.ScopeSequence + 1, out var next)) return;
            @event = next;
        }
    }

    private void ApplyReaction(Guid scopeId, long sequence, bool added, ReactionEventDto reaction)
    {
        var message = FindMaterializedMessage(scopeId, reaction.MessageId);
        var state = _reactionStates.GetValueOrDefault(scopeId)?.GetValueOrDefault(reaction.MessageId);
        var archived = state is null || message is null || message.IsDeleted
            ? _archive.Read(scopeId, reaction.MessageId)
            : null;
        var materialized = message is not null;
        message ??= archived?.Message is { } cold ? RefreshKnownReply(cold) : null;
        state ??= GetReactionState(scopeId, reaction.MessageId, archived?.Reactions);
        state.ApplyEvent(reaction, sequence, added, _userId);
        if (message is null || message.IsDeleted)
        {
            PersistColdReactions(scopeId, reaction.MessageId, archived?.Message, state);
            return;
        }

        var updated = message with { Reactions = state.Project(message.Reactions) };
        if (materialized) _messages[scopeId][message.Sequence] = updated;
        else PersistColdMessage(updated, archived);
        _messageSnapshots.Remove(scopeId);
    }

    private MessageReactionState GetReactionState(Guid scopeId, Guid messageId)
    {
        if (_reactionStates.TryGetValue(scopeId, out var messages) && messages.TryGetValue(messageId, out var state))
            return state;
        return GetReactionState(scopeId, messageId, _archive.Read(scopeId, messageId)?.Reactions);
    }

    private MessageReactionState GetReactionState(Guid scopeId, Guid messageId, ReactionStateSnapshot? saved)
    {
        if (!_reactionStates.TryGetValue(scopeId, out var messages))
            _reactionStates[scopeId] = messages = new Dictionary<Guid, MessageReactionState>();
        if (!messages.TryGetValue(messageId, out var state))
            messages[messageId] =
                state = saved is null ? new MessageReactionState() : MessageReactionState.Restore(saved);
        return state;
    }

    private MessageDto MergeMessage(MessageDto? current, MessageDto incoming, ReactionStateSnapshot? archivedReactions,
        long? reactionSequence = null)
    {
        if (archivedReactions is not null)
            GetReactionState(incoming.ChannelId, incoming.MessageId, archivedReactions);
        var preview = MergeReplyPreview(current?.ReplyPreview, incoming.ReplyPreview);
        var reactions = incoming.Reactions;
        if (reactionSequence is >= 0 && reactions is not null)
            GetReactionState(incoming.ChannelId, incoming.MessageId, archivedReactions)
                .ApplySnapshot(reactions, reactionSequence.Value);
        if (current is not null && (current.Version > incoming.Version || (current.IsDeleted && !incoming.IsDeleted)))
        {
            if (reactionSequence is null) reactions = current.Reactions;
            incoming = current;
        }

        if (incoming.IsDeleted) reactions = [];
        else if (_reactionStates.TryGetValue(incoming.ChannelId, out var states) &&
                 states.TryGetValue(incoming.MessageId, out var state))
            reactions = state.Project(current?.Reactions ?? reactions);
        else reactions ??= current?.Reactions;
        var poll = incoming.Poll;
        if (incoming is { IsDeleted: false, Kind: MessageKind.Poll } && current?.Poll is { } currentPoll &&
            (poll is null || currentPoll.Version > poll.Version ||
             (currentPoll.Version == poll.Version && currentPoll.MyBallotVersion > poll.MyBallotVersion)))
            poll = currentPoll;
        return RefreshKnownReply(incoming with
        {
            AuthorAvatarVersion = incoming.AuthorAvatarVersion > 0
                ? incoming.AuthorAvatarVersion
                : current?.AuthorAvatarVersion ?? 0,
            ReplyPreview = preview,
            Reactions = reactions,
            Content = incoming.IsDeleted ? null : incoming.Content,
            ProfileMentions = incoming.IsDeleted ? null : incoming.ProfileMentions,
            Attachments = incoming.IsDeleted ? [] : incoming.Attachments,
            Poll = incoming.IsDeleted ? null : poll
        });
    }
}
