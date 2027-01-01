namespace Rokat.Client.Core.Text;

/// <summary>Indexes live materialized messages while retaining cold message bodies and reaction ordering on disk.</summary>
public sealed partial class TextEventApplier
{
    private readonly TextSessionHistoryStore _archive;
    private readonly Dictionary<Guid, Dictionary<Guid, long>> _messageIds = [];

    public Task InitializeHistoryCacheAsync()
    {
        lock (_gate)
        {
            return _archive.InitializeAsync();
        }
    }

    public void ClearCachedMessages(Guid scope) => ClearCachedMessages(scope, null);

    /// <summary>Keeps only mutations confirmed during a non-rollback recovery for the next versioned history merge.</summary>
    internal void ClearCachedMessages(Guid scope, IReadOnlySet<Guid>? confirmed)
    {
        lock (_gate)
        {
            // The normal history merge compares message and poll versions and reaction cursors independently.
            var retained = confirmed is { Count: > 0 }
                ? confirmed.Select(id => (Id: id, Message: FindMessage(scope, id), Reactions: GetReactionState(scope, id)))
                    .ToArray()
                : null;
            MarkChanged(scope);
            _messages.Remove(scope);
            _messageSnapshots.Remove(scope);
            _reactionStates.Remove(scope);
            _messageIds.Remove(scope);
            _deletedMessages.Remove(scope);
            _archive.Clear(scope);

            if (retained is null) return;
            _reactionStates[scope] = retained.ToDictionary(item => item.Id, item => item.Reactions);
            foreach (var item in retained)
                if (item.Message is { } message)
                    ReplaceMessage(message);
        }
    }

    public MessageDto? GetMessage(Guid scope, Guid messageId)
    {
        lock (_gate)
        {
            return FindMessage(scope, messageId);
        }
    }

    public MessageDto? GetMaterializedMessage(Guid scope, Guid messageId)
    {
        lock (_gate)
        {
            return FindMaterializedMessage(scope, messageId);
        }
    }

    public int GetMaterializedCount(Guid scope)
    {
        lock (_gate)
        {
            return _messages.GetValueOrDefault(scope)?.Count ?? 0;
        }
    }

    public IReadOnlyList<Guid> GetMaterializedScopes()
    {
        lock (_gate)
        {
            return (Guid[])[.. _messages.Where(pair => pair.Value.Count > 0).Select(pair => pair.Key)];
        }
    }

    /// <summary>Reads a bounded page from both hot memory and the session archive without changing the replay cursor.</summary>
    public IReadOnlyList<MessageDto> ReadCachedPage(Guid scope, long? before, long? after, int limit,
        bool newestFirst = true)
    {
        lock (_gate)
        {
            var cold = _archive.ReadPage(scope, before, after, limit, newestFirst);
            IEnumerable<MessageDto> hot = _messages.TryGetValue(scope, out var current) ? current.Values : [];
            var candidates = hot.Where(message => (!before.HasValue || message.Sequence < before) &&
                                                  (!after.HasValue || message.Sequence > after)).Concat(cold)
                .DistinctBy(message => message.MessageId);
            var page = newestFirst
                ? candidates.OrderByDescending(message => message.Sequence).Take(limit)
                    .OrderBy(message => message.Sequence)
                : candidates.OrderBy(message => message.Sequence).Take(limit);
            return (MessageDto[])[.. page.Select(message => RefreshKnownReply(message))];
        }
    }

    /// <summary>Evicts farthest unprotected bodies only after their complete state has been stored successfully.</summary>
    public bool TrimMessages(Guid scope, int maximum, long? anchor, IReadOnlySet<Guid> protectedIds)
    {
        lock (_gate)
        {
            if (!_messages.TryGetValue(scope, out var messages) || messages.Count <= maximum) return false;
            var centre = anchor ?? messages.Keys.Last();
            var candidates = messages.Values.Where(message => !protectedIds.Contains(message.MessageId))
                .OrderByDescending(message => Math.Abs((double)message.Sequence - centre))
                .Take(Math.Max(0, messages.Count - maximum)).ToArray();
            return SpillMessages(scope, messages, candidates);
        }
    }

    public void RetainMessages(Guid scope, IReadOnlySet<Guid> retainedIds)
    {
        lock (_gate)
        {
            if (!_messages.TryGetValue(scope, out var messages)) return;
            SpillMessages(scope, messages, [.. messages.Values.Where(message => !retainedIds.Contains(message.MessageId))]);
        }
    }

    private bool SpillMessages(Guid scope, SortedDictionary<long, MessageDto> messages, MessageDto[] candidates)
    {
        if (candidates.Length == 0) return false;
        // A failed spill leaves the complete hot window available for the next attempt.
        foreach (var message in candidates) PersistColdMessage(message);
        var index = _messageIds[scope];
        foreach (var message in candidates)
        {
            messages.Remove(message.Sequence);
            if (index.TryGetValue(message.MessageId, out var sequence) && sequence == message.Sequence)
                index.Remove(message.MessageId);
        }

        if (index.Count == 0) _messageIds.Remove(scope);
        _messageSnapshots.Remove(scope);
        MarkChanged(scope);
        return true;
    }

    /// <summary>Captures a hot window and its reactions before writing outside the live locks.</summary>
    internal SpillPlan? PrepareSpill(Guid scope, IReadOnlySet<Guid> retainedIds)
    {
        lock (_gate)
        {
            if (!_messages.TryGetValue(scope, out var messages)) return null;
            var entries = messages.Values.Where(message => !retainedIds.Contains(message.MessageId))
                .Select(message => new TextSessionHistoryStore.SpillEntry(message,
                    _reactionStates.GetValueOrDefault(scope)?.GetValueOrDefault(message.MessageId)?.Capture()))
                .ToArray();
            return entries.Length == 0 ? null : new SpillPlan(scope, GetMessages(scope),
                _scopeRevisions.GetValueOrDefault(scope), _archive.Version, entries);
        }
    }

    internal long? WriteSpill(SpillPlan plan) =>
        _archive.TryWriteBatch(plan.Scope, plan.Entries, plan.ArchiveVersion);

    /// <summary>Removes only an unchanged window whose spill was successfully written.</summary>
    internal bool CommitSpill(SpillPlan plan, long archiveVersion)
    {
        lock (_gate)
        {
            if (_scopeRevisions.GetValueOrDefault(plan.Scope) != plan.ScopeRevision ||
                !ReferenceEquals(GetMessages(plan.Scope), plan.HotSnapshot) ||
                _archive.Version != archiveVersion ||
                !_messages.TryGetValue(plan.Scope, out var messages) ||
                !_messageIds.TryGetValue(plan.Scope, out var index)) return false;
            foreach (var entry in plan.Entries)
            {
                messages.Remove(entry.Message.Sequence);
                index.Remove(entry.Message.MessageId);
                _reactionStates.GetValueOrDefault(plan.Scope)?.Remove(entry.Message.MessageId);
            }
            if (index.Count == 0) _messageIds.Remove(plan.Scope);
            _messageSnapshots.Remove(plan.Scope);
            MarkChanged(plan.Scope);
            return true;
        }
    }

    internal sealed record SpillPlan(Guid Scope, IReadOnlyList<MessageDto> HotSnapshot, long ScopeRevision,
        long ArchiveVersion, TextSessionHistoryStore.SpillEntry[] Entries);

    private Dictionary<Guid, long> GetMessageIndex(Guid scope)
    {
        if (!_messageIds.TryGetValue(scope, out var index)) _messageIds[scope] = index = [];
        return index;
    }

    private MessageDto? FindMaterializedMessage(Guid scope, Guid messageId)
    {
        return _messageIds.TryGetValue(scope, out var index) && index.TryGetValue(messageId, out var sequence) &&
               _messages.TryGetValue(scope, out var messages) && messages.TryGetValue(sequence, out var message)
            ? message
            : null;
    }

    private MessageDto? FindMessage(Guid scope, Guid messageId)
    {
        if (FindMaterializedMessage(scope, messageId) is { } materialized) return materialized;
        var archived = _archive.Read(scope, messageId)?.Message;
        return archived is null ? null : RefreshKnownReply(archived);
    }

    private void PersistColdMessage(MessageDto message)
    {
        PersistColdMessage(message,
            _reactionStates.GetValueOrDefault(message.ChannelId)?.ContainsKey(message.MessageId) == true
                ? null
                : _archive.Read(message.ChannelId, message.MessageId));
    }

    private void PersistColdMessage(MessageDto message, TextSessionHistoryStore.ArchiveEntry? archived)
    {
        var state = _reactionStates.GetValueOrDefault(message.ChannelId)?.GetValueOrDefault(message.MessageId);
        _archive.Write(message.ChannelId, message.MessageId, message, state?.Capture() ?? archived?.Reactions);
        _reactionStates.GetValueOrDefault(message.ChannelId)?.Remove(message.MessageId);
    }

    private void PersistColdReactions(Guid scope, Guid messageId)
    {
        var state = _reactionStates.GetValueOrDefault(scope)?.GetValueOrDefault(messageId);
        if (state is null) return;
        PersistColdReactions(scope, messageId, _archive.Read(scope, messageId)?.Message, state);
    }

    private void PersistColdReactions(Guid scope, Guid messageId, MessageDto? message, MessageReactionState state)
    {
        _archive.Write(scope, messageId, message, state.Capture());
        _reactionStates[scope].Remove(messageId);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _messages.Clear();
            _messageSnapshots.Clear();
            _reactionStates.Clear();
            _messageIds.Clear();
            _deletedMessages.Clear();
            _gaps.Clear();
            _sequences.Clear();
            _archive.Dispose();
        }
    }
}
