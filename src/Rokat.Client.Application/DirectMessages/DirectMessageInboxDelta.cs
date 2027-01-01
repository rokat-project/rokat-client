namespace Rokat.Client.Application.DirectMessages;

/// <summary>Applies one authenticated local inbox change without rewriting unchanged conversation history.</summary>
internal sealed record DirectInboxDelta(Guid ExpectedInboxId, DirectInboxMetadata? Metadata,
    DirectSequenceDelta<DirectMessagePreKey>? PendingPreKeys,
    DirectConversationDelta[] Conversations, Guid[] RemovedConversations,
    DirectSequenceDelta<DirectOutgoing>? Outbox, DirectSequenceDelta<DirectAccepted>? Accepted)
{
    public static DirectInboxDelta Between(DirectInboxState previous, DirectInboxState next,
        out bool removedMessageText)
    {
        if (previous.InboxId != next.InboxId)
            throw new InvalidOperationException("A new inbox requires a checkpoint instead of a delta.");

        removedMessageText = false;
        DirectConversationDelta[] changes = [];
        Guid[] removed = [];
        if (!ReferenceEquals(previous.Conversations, next.Conversations))
        {
            var conversationChanges = new List<DirectConversationDelta>();
            foreach (var (peerId, conversation) in next.Conversations)
            {
                if (previous.Conversations.TryGetValue(peerId, out var old))
                {
                    var change = DirectConversationDelta.Between(old, conversation, ref removedMessageText);
                    if (change is not null) conversationChanges.Add(change);
                }
                else conversationChanges.Add(DirectConversationDelta.Add(conversation));
            }
            changes = [.. conversationChanges];
            removed = [.. previous.Conversations.Keys.Where(peerId => !next.Conversations.ContainsKey(peerId))];
        }

        var previousMetadata = DirectInboxMetadata.From(previous);
        var nextMetadata = DirectInboxMetadata.From(next);
        return new DirectInboxDelta(previous.InboxId,
            previousMetadata == nextMetadata ? null : nextMetadata,
            DirectSequenceDelta<DirectMessagePreKey>.Between(previous.PendingPreKeys, next.PendingPreKeys),
            changes, removed,
            DirectSequenceDelta<DirectOutgoing>.Between(previous.Outbox, next.Outbox),
            DirectSequenceDelta<DirectAccepted>.Between(previous.Accepted, next.Accepted, allowPrefixRemoval: true));
    }

    public DirectInboxState Apply(DirectInboxState previous)
    {
        if (Conversations is null || RemovedConversations is null || Conversations.Any(change => change is null))
            throw new InvalidDataException("The direct-message delta has an invalid conversation list.");
        if (Metadata is { ServerName: null } || RemovedConversations.Distinct().Count() != RemovedConversations.Length)
            throw new InvalidDataException("The direct-message delta has invalid inbox metadata.");
        if (previous.InboxId != ExpectedInboxId)
            throw new InvalidDataException("The direct-message delta belongs to another inbox.");

        var state = Metadata?.Apply(previous) ?? previous;
        if (PendingPreKeys is not null)
            state = state with
            {
                PendingPreKeys = PendingPreKeys.Apply(state.PendingPreKeys) ??
                throw new InvalidDataException("The pending pre-key list cannot be null.")
            };
        if (Outbox is not null) state = state with
        {
            Outbox = Outbox.Apply(state.Outbox) ??
            throw new InvalidDataException("The direct-message outbox cannot be null.")
        };
        if (Accepted is not null) state = state with
        {
            Accepted = Accepted.Apply(state.Accepted) ??
            throw new InvalidDataException("The accepted-envelope list cannot be null.")
        };
        if (Conversations.Length == 0 && RemovedConversations.Length == 0) return state;

        var conversations = new Dictionary<Guid, DirectConversation>(state.Conversations);
        if (RemovedConversations.Any(peerId => !conversations.Remove(peerId)))
            throw new InvalidDataException("The direct-message delta removes a missing conversation.");
        foreach (var change in Conversations)
        {
            if (change.PeerId != change.NewConversation?.PeerId && change.NewConversation is not null)
                throw new InvalidDataException("The direct-message delta contains an invalid conversation key.");
            if (change.NewConversation is { } added)
            {
                if (added.PeerId != change.PeerId || added.DisplayName is null || added.Operations is null ||
                    added.Sessions is null || added.Files?.Any(file => file is null) == true ||
                    added.Operations.Any(operation => operation is null) ||
                    added.Sessions.Any(pair => pair.Key is null || pair.Value is null))
                    throw new InvalidDataException("The direct-message delta adds an invalid conversation.");
                if (!conversations.TryAdd(change.PeerId, added))
                    throw new InvalidDataException("The direct-message delta adds a duplicate conversation.");
            }
            else if (conversations.TryGetValue(change.PeerId, out var existing))
                conversations[change.PeerId] = change.Apply(existing);
            else throw new InvalidDataException("The direct-message delta updates a missing conversation.");
        }
        return state with { Conversations = conversations };
    }
}

/// <summary>Stores inbox-level fields that can change independently of conversations.</summary>
internal sealed record DirectInboxMetadata(Guid InboxId, long Generation, bool NeedsActivation, string ServerName,
    string? AccountState, DirectMessagePublicIdentity? Identity, DirectMessagePreKey? FallbackKey,
    string? ProfilePublicKey, IReadOnlyList<DirectOperation>? PendingCalls = null)
{
    public static DirectInboxMetadata From(DirectInboxState state) => new(state.InboxId, state.Generation,
        state.NeedsActivation, state.ServerName, state.AccountState, state.Identity, state.FallbackKey,
        state.ProfilePublicKey, state.PendingCalls);

    public DirectInboxState Apply(DirectInboxState state) => state with
    {
        InboxId = InboxId,
        Generation = Generation,
        NeedsActivation = NeedsActivation,
        ServerName = ServerName,
        AccountState = AccountState,
        Identity = Identity,
        FallbackKey = FallbackKey,
        ProfilePublicKey = ProfilePublicKey,
        PendingCalls = PendingCalls
    };
}

/// <summary>Describes sparse changes to one conversation while preserving its operation order.</summary>
internal sealed record DirectConversationDelta(Guid PeerId, DirectConversation? NewConversation,
    DirectConversationMetadata? Metadata, DirectSequenceDelta<DirectOperation>? Operations,
    DirectPeerSessionMapDelta? Sessions, DirectSequenceDelta<DirectMessageSavedFile>? Files,
    DirectSearchIndexDelta? SearchIndex, DirectSequenceDelta<Guid>? ClearedMessageIds = null,
    DirectSequenceDelta<Guid>? ReadMessageIds = null)
{
    public static DirectConversationDelta Add(DirectConversation conversation) => new(conversation.PeerId,
        conversation, null, null, null, null, null);

    public static DirectConversationDelta? Between(DirectConversation previous, DirectConversation next,
        ref bool removedMessageText)
    {
        if (ReferenceEquals(previous, next)) return null;
        var operations = DirectSequenceDelta<DirectOperation>.Between(previous.Operations, next.Operations);
        if (operations is not null && HasRemovedMessageText(previous.Operations, operations))
            removedMessageText = true;
        var sessions = DirectPeerSessionMapDelta.Between(previous.Sessions, next.Sessions);
        var files = DirectSequenceDelta<DirectMessageSavedFile>.Between(previous.Files, next.Files);
        var searchIndex = DirectSearchIndexDelta.Between(previous.SearchIndex, next.SearchIndex);
        var clearedIds = DirectSequenceDelta<Guid>.Between(previous.ClearedMessageIds, next.ClearedMessageIds);
        var readIds = DirectSequenceDelta<Guid>.Between(previous.ReadMessageIds, next.ReadMessageIds);
        var previousMetadata = DirectConversationMetadata.From(previous);
        var nextMetadata = DirectConversationMetadata.From(next);
        var metadata = previousMetadata == nextMetadata ? null : nextMetadata;
        return operations is null && sessions is null && files is null && searchIndex is null &&
               metadata is null && clearedIds is null && readIds is null
            ? null
            : new DirectConversationDelta(next.PeerId, null, metadata, operations, sessions, files, searchIndex, clearedIds, readIds);
    }

    public DirectConversation Apply(DirectConversation previous)
    {
        var conversation = Metadata?.Apply(previous) ?? previous;
        if (Operations is not null) conversation = conversation with
        {
            Operations = Operations.Apply(conversation.Operations) ??
                throw new InvalidDataException("The conversation operation list cannot be null.")
        };
        if (Sessions is not null) conversation = conversation with
        {
            Sessions = Sessions.Apply(conversation.Sessions) ??
                throw new InvalidDataException("The conversation session map cannot be null.")
        };
        if (Files is not null) conversation = conversation with { Files = Files.Apply(conversation.Files) };
        if (SearchIndex is not null)
            conversation = conversation with { SearchIndex = SearchIndex.Apply(conversation.SearchIndex) };
        if (ClearedMessageIds is not null)
            conversation = conversation with { ClearedMessageIds = ClearedMessageIds.Apply(conversation.ClearedMessageIds) };
        if (ReadMessageIds is not null)
            conversation = conversation with { ReadMessageIds = ReadMessageIds.Apply(conversation.ReadMessageIds) };
        return conversation;
    }

    private static bool HasRemovedMessageText(IReadOnlyList<DirectOperation> previous,
        DirectSequenceDelta<DirectOperation> delta)
    {
        if (!delta.Replace)
            return delta.Patches.Any(patch => patch.Index < previous.Count &&
                                              IsRedaction(patch.Value, previous[patch.Index]));

        var oldOperations = previous.ToDictionary(operation => (operation.AuthorId, operation.OperationId));
        return (delta.Replacement ?? []).Any(operation =>
            IsRedaction(operation, oldOperations.GetValueOrDefault((operation.AuthorId, operation.OperationId))));
    }

    private static bool IsRedaction(DirectOperation operation, DirectOperation? previous) =>
        previous is { Value.Length: > 0 } && operation.Value.Length == 0 &&
        operation.OperationId == previous.OperationId && operation.AuthorId == previous.AuthorId &&
        operation.Kind is DirectOperationKind.Message or DirectOperationKind.Edit;
}

/// <summary>Stores conversation settings and identity fields separately from its larger history collections.</summary>
internal sealed record DirectConversationMetadata(Guid PeerId, string DisplayName, bool Muted, bool Blocked,
    string? PeerProfileKey, string? PendingIdentity, string? VerifiedFingerprint, int Unread,
    bool IsDeleted, long MuteRevision, Guid MuteDeviceId, bool SendReadReceipts)
{
    public static DirectConversationMetadata From(DirectConversation conversation) => new(conversation.PeerId,
        conversation.DisplayName, conversation.Muted, conversation.Blocked, conversation.PeerProfileKey,
        conversation.PendingIdentity, conversation.VerifiedFingerprint, conversation.Unread,
        conversation.IsDeleted, conversation.MuteRevision, conversation.MuteDeviceId, conversation.SendReadReceipts);

    public DirectConversation Apply(DirectConversation conversation) => conversation with
    {
        PeerId = PeerId,
        DisplayName = DisplayName,
        Muted = Muted,
        Blocked = Blocked,
        PeerProfileKey = PeerProfileKey,
        PendingIdentity = PendingIdentity,
        VerifiedFingerprint = VerifiedFingerprint,
        Unread = Unread,
        MuteRevision = MuteRevision,
        MuteDeviceId = MuteDeviceId,
        SendReadReceipts = SendReadReceipts,
        IsDeleted = IsDeleted
    };
}

/// <summary>Describes list replacement, append, prefix removal, and indexed patches for one inbox field.</summary>
internal sealed record DirectSequenceDelta<T>(bool WasNull, bool IsNull, bool Replace, T[]? Replacement,
    int PrefixRemoved, DirectSequencePatch<T>[] Patches, T[] Appended, int ExpectedCount)
{
    public static DirectSequenceDelta<T>? Between(IReadOnlyList<T>? previous, IReadOnlyList<T>? next,
        bool allowPrefixRemoval = false)
    {
        if (ReferenceEquals(previous, next)) return null;

        var oldCount = previous?.Count ?? 0;
        var newCount = next?.Count ?? 0;
        var comparer = EqualityComparer<T>.Default;
        if (previous is null && next is { Count: 0 })
            return new DirectSequenceDelta<T>(true, false, true, [], 0, [], [], 0);
        if (next is null)
            return new DirectSequenceDelta<T>(previous is null, true, true, null, 0, [], [], oldCount);

        var prefixRemoved = allowPrefixRemoval && previous is not null
            ? FindRemovedPrefix(previous, next, comparer)
            : 0;
        if (prefixRemoved > 0)
        {
            var overlap = oldCount - prefixRemoved;
            return new DirectSequenceDelta<T>(previous is null, false, false, null, prefixRemoved, [],
                CopyRange(next, overlap, newCount - overlap), oldCount);
        }

        if (newCount < oldCount)
            return new DirectSequenceDelta<T>(previous is null, false, true, CopyRange(next, 0, newCount), 0, [], [], oldCount);

        List<DirectSequencePatch<T>>? patches = null;
        for (var index = 0; index < oldCount; index++)
            if (!comparer.Equals(previous![index], next[index]))
                (patches ??= []).Add(new DirectSequencePatch<T>(index, next[index]));
        if (oldCount == newCount && patches is null) return null;
        return new DirectSequenceDelta<T>(previous is null, false, false, null, 0, patches?.ToArray() ?? [],
            CopyRange(next, oldCount, newCount - oldCount), oldCount);
    }

    public IReadOnlyList<T>? Apply(IReadOnlyList<T>? previous)
    {
        if (ExpectedCount < 0 || Patches is null || Appended is null ||
            Patches.Any(patch => patch is null || patch.Value is null) || Appended.Any(item => item is null) ||
            Replace && !IsNull && Replacement is null || Replace && Replacement?.Any(item => item is null) == true)
            throw new InvalidDataException("The direct-message delta contains invalid list data.");
        var oldCount = previous?.Count ?? 0;
        if (oldCount != ExpectedCount || WasNull != previous is null)
            throw new InvalidDataException("The direct-message delta list has an unexpected base.");
        if (Replace)
        {
            if (IsNull ? Replacement is not null : Replacement is null)
                throw new InvalidDataException("The direct-message delta contains invalid replacement flags.");
            return IsNull ? null : Replacement ?? [];
        }

        if (IsNull || PrefixRemoved < 0 || PrefixRemoved > oldCount)
            throw new InvalidDataException("The direct-message delta removes an invalid list prefix.");
        var remaining = oldCount - PrefixRemoved;
        var result = new T[remaining + Appended.Length];
        for (var index = 0; index < remaining; index++) result[index] = previous![PrefixRemoved + index];
        var seen = new HashSet<int>();
        foreach (var patch in Patches)
        {
            if (patch.Index < 0 || patch.Index >= remaining || !seen.Add(patch.Index))
                throw new InvalidDataException("The direct-message delta contains an invalid list patch.");
            result[patch.Index] = patch.Value;
        }
        for (var index = 0; index < Appended.Length; index++) result[remaining + index] = Appended[index];
        return result;
    }

    private static int FindRemovedPrefix(IReadOnlyList<T> previous, IReadOnlyList<T> next,
        EqualityComparer<T> comparer)
    {
        if (next.Count == 0) return previous.Count;
        var removed = -1;
        for (var index = 0; index < previous.Count; index++)
            if (comparer.Equals(previous[index], next[0]))
            {
                removed = index;
                break;
            }
        if (removed <= 0) return 0;
        var overlap = previous.Count - removed;
        if (overlap > next.Count) return 0;
        for (var index = 0; index < overlap; index++)
            if (!comparer.Equals(previous[removed + index], next[index])) return 0;
        return removed;
    }

    private static T[] CopyRange(IReadOnlyList<T> source, int start, int count)
    {
        if (count == 0) return [];
        var result = new T[count];
        for (var index = 0; index < count; index++) result[index] = source[start + index];
        return result;
    }
}

internal sealed record DirectSequencePatch<T>(int Index, T Value);

/// <summary>Describes map insertions, replacements, removals, and explicit null-versus-empty state.</summary>
internal sealed record DirectMapDelta<TKey, TValue>(bool WasNull, bool IsNull, bool Replace,
    KeyValuePair<TKey, TValue>[]? Replacement, DirectMapPatch<TKey, TValue>[] Patches, TKey[] Removed)
    where TKey : notnull
{
    public static DirectMapDelta<TKey, TValue>? Between(IReadOnlyDictionary<TKey, TValue>? previous,
        IReadOnlyDictionary<TKey, TValue>? next)
    {
        if (ReferenceEquals(previous, next)) return null;
        if (previous is null && next is null) return null;
        if (next is null) return new DirectMapDelta<TKey, TValue>(previous is null, true, true, null, [], []);

        if (previous is null)
            return new DirectMapDelta<TKey, TValue>(true, false, true, [.. next], [], []);
        var patches = new List<DirectMapPatch<TKey, TValue>>();
        foreach (var (key, value) in next)
            if (!previous.TryGetValue(key, out var oldValue) || !EqualityComparer<TValue>.Default.Equals(oldValue, value))
                patches.Add(new DirectMapPatch<TKey, TValue>(key, value));
        TKey[] removed = [.. previous.Keys.Where(key => !next.ContainsKey(key))];
        if (patches.Count == 0 && removed.Length == 0) return null;
        return new DirectMapDelta<TKey, TValue>(false, false, false, null, [.. patches], removed);
    }

    public IReadOnlyDictionary<TKey, TValue>? Apply(IReadOnlyDictionary<TKey, TValue>? previous)
    {
        if (Patches is null || Removed is null || Patches.Any(patch => patch is null || patch.Key is null ||
                patch.Value is null) || Removed.Any(key => key is null) ||
            Replace && !IsNull && Replacement is null || Replace && Replacement?.Any(pair => pair.Key is null ||
                pair.Value is null) == true)
            throw new InvalidDataException("The direct-message delta contains invalid map data.");
        if (WasNull != previous is null)
            throw new InvalidDataException("The direct-message delta map has an unexpected base.");
        if (Replace)
        {
            if (IsNull ? Replacement is not null : Replacement is null)
                throw new InvalidDataException("The direct-message delta contains invalid map replacement flags.");
            if (IsNull) return null;
            var replacement = Replacement ?? [];
            var map = new Dictionary<TKey, TValue>(replacement.Length);
            return replacement.All(pair => map.TryAdd(pair.Key, pair.Value))
                ? map
                : throw new InvalidDataException("The direct-message delta replaces a map with duplicate keys.");
        }
        if (IsNull || WasNull) throw new InvalidDataException("The direct-message delta has invalid map flags.");
        var result = previous!.ToDictionary(pair => pair.Key, pair => pair.Value);
        var removed = new HashSet<TKey>();
        if (Removed.Any(key => !removed.Add(key) || !result.Remove(key)))
            throw new InvalidDataException("The direct-message delta removes a missing or duplicate map entry.");
        var patched = new HashSet<TKey>();
        foreach (var patch in Patches)
            if (removed.Contains(patch.Key) || !patched.Add(patch.Key))
                throw new InvalidDataException("The direct-message delta contains a duplicate map patch.");
            else result[patch.Key] = patch.Value;
        return result;
    }
}

internal sealed record DirectMapPatch<TKey, TValue>(TKey Key, TValue Value) where TKey : notnull;

internal sealed record DirectSearchIndexDelta(bool WasNull, bool IsNull, bool Replace,
    KeyValuePair<Guid, string>[]? Replacement, DirectMapPatch<Guid, string>[] Patches, Guid[] Removed)
{
    public static DirectSearchIndexDelta? Between(IReadOnlyDictionary<Guid, string>? previous,
        IReadOnlyDictionary<Guid, string>? next)
    {
        var delta = DirectMapDelta<Guid, string>.Between(previous, next);
        return delta is null ? null : new DirectSearchIndexDelta(delta.WasNull, delta.IsNull, delta.Replace,
            delta.Replacement, delta.Patches, delta.Removed);
    }

    public IReadOnlyDictionary<Guid, string>? Apply(IReadOnlyDictionary<Guid, string>? previous) =>
        new DirectMapDelta<Guid, string>(WasNull, IsNull, Replace, Replacement, Patches, Removed).Apply(previous);
}

internal sealed record DirectPeerSessionMapDelta(bool WasNull, bool IsNull, bool Replace,
    KeyValuePair<string, DirectPeerSession>[]? Replacement, DirectMapPatch<string, DirectPeerSession>[] Patches,
    string[] Removed)
{
    public static DirectPeerSessionMapDelta? Between(IReadOnlyDictionary<string, DirectPeerSession>? previous,
        IReadOnlyDictionary<string, DirectPeerSession>? next)
    {
        var delta = DirectMapDelta<string, DirectPeerSession>.Between(previous, next);
        return delta is null ? null : new DirectPeerSessionMapDelta(delta.WasNull, delta.IsNull, delta.Replace,
            delta.Replacement, delta.Patches, delta.Removed);
    }

    public IReadOnlyDictionary<string, DirectPeerSession>? Apply(
        IReadOnlyDictionary<string, DirectPeerSession>? previous) =>
        new DirectMapDelta<string, DirectPeerSession>(WasNull, IsNull, Replace, Replacement, Patches, Removed)
            .Apply(previous);
}
