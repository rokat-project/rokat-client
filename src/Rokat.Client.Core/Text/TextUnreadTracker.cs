using System.Text.Json;
using System.Text.Json.Serialization;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Core.Text;

/// <summary>Persists local read progress and unread message identities without server read acknowledgements.</summary>
public sealed class TextUnreadTracker : IAsyncDisposable
{
    private readonly Guid _userId;
    private readonly string? _path;
    private readonly IProfileFileAccess? _fileAccess;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, LocalChannelReadState> _channels;
    // Derived from ParentForumId under _gate. Badge updates visit only the requested forum.
    private readonly Dictionary<Guid, HashSet<Guid>> _topicsByForum = [];
    private Task _writer = Task.CompletedTask;
    private bool _writing;
    private bool _dirty;
    // Only WriteAsync reads or changes these fields, so the writer owns them without atomics.
    private long _nextWriteFailureLogAt;
    private long _suppressedWriteFailures;

    public TextUnreadTracker(Guid userId, string? path = null, IProfileFileAccess? fileAccess = null)
    {
        _userId = userId;
        _path = path;
        _fileAccess = fileAccess;
        try
        {
            _channels = path is not null && (fileAccess is not null || File.Exists(path))
                ? JsonSerializer.Deserialize(fileAccess?.Read(path) ?? File.ReadAllBytes(path),
                    ClientCoreJsonContext.Default.DictionaryGuidLocalChannelReadState) ?? []
                : [];
            foreach (var id in _channels.Where(pair => pair.Key == Guid.Empty || pair.Value is null ||
                                                       pair.Value.ReadSequence < 0 || pair.Value.EventSequence < 0 ||
                                                       pair.Value.Unread is null || pair.Value.MentionedUnread is null)
                         .Select(pair => pair.Key).ToArray())
                _channels.Remove(id);
            foreach (var (id, state) in _channels)
            {
                if (state.ParentForumId is { } parent) AddForumTopic(parent, id);
                state.Unread.RemoveWhere(sequence => sequence <= state.ReadSequence);
                state.MentionedUnread.RemoveWhere(sequence => !state.Unread.Contains(sequence));
                PruneMentionVersions(state);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            if (exception is not (FileNotFoundException or DirectoryNotFoundException))
                ClientFailureDiagnostics.Record(exception, "Text.UnreadProgress", stage: "Load",
                    failureCode: "LocalStateUnavailable");
            _channels = [];
        }
    }

    /// <summary>Starts unknown channels at the current event boundary, treating their existing messages as read.</summary>
    public long Initialize(Guid channelId, long eventSequence)
    {
        lock (_gate)
        {
            if (_channels.TryGetValue(channelId, out var existing) && existing.EventSequence <= eventSequence)
                return existing.EventSequence;
            _channels[channelId] = new LocalChannelReadState
            {
                EventSequence = Math.Max(0, eventSequence),
                ParentForumId = existing?.ParentForumId
            };
            Persist();
            return Math.Max(0, eventSequence);
        }
    }

    public bool Apply(MessageDto message, long eventSequence = long.MaxValue, bool created = true)
    {
        lock (_gate)
        {
            if (message.ChannelId == Guid.Empty || message.Sequence < 1) return false;
            var added = false;
            if (!_channels.TryGetValue(message.ChannelId, out var state))
            {
                _channels[message.ChannelId] = state = new LocalChannelReadState();
                added = true;
            }

            if (eventSequence < state.EventSequence) return false;
            var incoming = created && !message.IsDeleted && message.AuthorId != _userId &&
                           message.Sequence > state.ReadSequence && state.Unread.Add(message.Sequence);
            var removed = (message.IsDeleted || message.AuthorId == _userId) && state.Unread.Remove(message.Sequence);
            var mentionChanged = false;
            if (removed)
            {
                mentionChanged = state.MentionedUnread.Remove(message.Sequence);
                state.ForumMentionVersions?.Remove(message.Sequence);
            }
            // A forum publication can already include edits made after the topic's original creation event.
            else if (incoming || ((!created || state.ParentForumId.HasValue && message.Version > 1) &&
                                  state.Unread.Contains(message.Sequence)))
                mentionChanged = SetMention(state, message.Sequence, message.Version,
                    message.MentionedProfileIds?.Contains(_userId) == true);

            var previousEventSequence = state.EventSequence;
            if (eventSequence != long.MaxValue) state.EventSequence = Math.Max(state.EventSequence, eventSequence);
            if (added || incoming || removed || mentionChanged ||
                state.EventSequence != previousEventSequence) Persist();
            return incoming;
        }
    }

    /// <summary>Starts a topic without discarding unread identities already received through its forum.</summary>
    public long EnsureInitialized(Guid channelId)
    {
        lock (_gate)
        {
            if (_channels.TryGetValue(channelId, out var existing)) return existing.EventSequence;
            _channels[channelId] = new LocalChannelReadState();
            Persist();
            return 0;
        }
    }

    /// <summary>Remembers the forum independently of opened topic scopes so aggregate badges survive navigation and restart.</summary>
    public void SetForumParent(Guid channelId, Guid forumId)
    {
        if (channelId == Guid.Empty || forumId == Guid.Empty || channelId == forumId)
            throw new ArgumentException("A topic and its distinct forum are required.");
        lock (_gate)
        {
            if (!_channels.TryGetValue(channelId, out var state))
                _channels[channelId] = state = new LocalChannelReadState();
            if (state.ParentForumId == forumId) return;
            if (state.ParentForumId is { } previous) RemoveForumTopic(previous, channelId);
            state.ParentForumId = forumId;
            AddForumTopic(forumId, channelId);
            Persist();
        }
    }

    /// <summary>Counts forum activity by message identity without confusing message sequence with the topic's event cursor.</summary>
    public bool ApplyForumMessage(MessageDto message, Guid forumId, bool created = true)
    {
        if (message.ChannelId == Guid.Empty || forumId == Guid.Empty || message.ChannelId == forumId) return false;
        SetForumParent(message.ChannelId, forumId);
        return Apply(message, created: created);
    }

    /// <summary>Updates only a known unread message without advancing the topic's independent event cursor.</summary>
    internal void ApplyForumMentions(Guid forumId, Guid topicId, ForumMessageMentionsDto update)
    {
        lock (_gate)
        {
            if (update.MessageVersion < 2 || !_channels.TryGetValue(topicId, out var state) ||
                state.ParentForumId != forumId || !state.Unread.Contains(update.MessageSequence)) return;
            if (SetMention(state, update.MessageSequence, update.MessageVersion, update.IsMentioned)) Persist();
        }
    }

    private static bool SetMention(LocalChannelReadState state, long sequence, long version, bool mentioned)
    {
        // The forum and topic have independent cursors. Compare only versions of this unread message.
        var advanced = false;
        if (state.ParentForumId.HasValue)
        {
            var current = state.ForumMentionVersions?.GetValueOrDefault(sequence, 1L) ?? 1L;
            if (version < current) return false;
            if (version > current)
            {
                (state.ForumMentionVersions ??= [])[sequence] = version;
                advanced = true;
            }
        }

        var changed = mentioned ? state.MentionedUnread.Add(sequence) : state.MentionedUnread.Remove(sequence);
        return advanced || changed;
    }

    private static void PruneMentionVersions(LocalChannelReadState state)
    {
        if (state.ForumMentionVersions is not { } versions) return;
        foreach (var sequence in versions.Keys)
            if (!state.Unread.Contains(sequence)) versions.Remove(sequence);
        if (versions.Count == 0) state.ForumMentionVersions = null;
    }

    public Guid? GetForumParent(Guid channelId)
    {
        lock (_gate)
        {
            return _channels.GetValueOrDefault(channelId)?.ParentForumId;
        }
    }

    public long GetForumUnread(Guid forumId)
    {
        lock (_gate)
        {
            if (!_topicsByForum.TryGetValue(forumId, out var topics)) return 0;
            long total = 0;
            foreach (var id in topics) total += _channels[id].Unread.Count;
            return total;
        }
    }

    internal IReadOnlyList<(Guid ScopeId, long Unread, long Mentions)> GetForumTopicUnread(Guid forumId)
    {
        lock (_gate)
        {
            if (!_topicsByForum.TryGetValue(forumId, out var topics)) return [];
            var result = new (Guid ScopeId, long Unread, long Mentions)[topics.Count];
            var index = 0;
            foreach (var id in topics)
            {
                var state = _channels[id];
                result[index++] = (id, state.Unread.Count, state.MentionedUnread.Count);
            }
            return result;
        }
    }

    public void Advance(Guid channelId, long eventSequence)
    {
        lock (_gate)
        {
            if (!_channels.TryGetValue(channelId, out var state) || state.EventSequence >= eventSequence) return;
            state.EventSequence = eventSequence;
            Persist();
        }
    }

    public void MarkRead(Guid channelId, long sequence)
    {
        if (channelId == Guid.Empty || sequence < 0) throw new ArgumentOutOfRangeException(nameof(sequence));
        lock (_gate)
        {
            if (!_channels.TryGetValue(channelId, out var state))
                _channels[channelId] = state = new LocalChannelReadState();
            if (state.ReadSequence >= sequence) return;
            state.ReadSequence = sequence;
            state.Unread.RemoveWhere(item => item <= sequence);
            state.MentionedUnread.RemoveWhere(item => item <= sequence);
            PruneMentionVersions(state);
            Persist();
        }
    }

    public long GetReadSequence(Guid channelId)
    {
        lock (_gate)
        {
            return _channels.GetValueOrDefault(channelId)?.ReadSequence ?? 0;
        }
    }

    /// <summary>Returns the locally confirmed positions, including topics that are currently closed.</summary>
    internal IReadOnlyDictionary<Guid, long> GetReadPositions()
    {
        lock (_gate)
            return _channels.ToDictionary(pair => pair.Key, pair => pair.Value.ReadSequence);
    }

    /// <summary>Returns the event boundary whose unread effects have actually been applied.</summary>
    public long GetEventSequence(Guid channelId)
    {
        lock (_gate)
        {
            return _channels.GetValueOrDefault(channelId)?.EventSequence ?? 0;
        }
    }

    public long GetUnread(Guid channelId)
    {
        lock (_gate)
        {
            return _channels.GetValueOrDefault(channelId)?.Unread.Count ?? 0;
        }
    }

    /// <summary>Returns the earliest message identity recorded as unread for the channel.</summary>
    public long? GetFirstUnreadSequence(Guid channelId)
    {
        lock (_gate)
        {
            return _channels.GetValueOrDefault(channelId) is { Unread.Count: > 0 } state
                ? state.Unread.Min()
                : null;
        }
    }

    public long GetMentionUnread(Guid channelId)
    {
        lock (_gate)
        {
            return _channels.GetValueOrDefault(channelId)?.MentionedUnread.Count ?? 0;
        }
    }

    public void Clear(Guid channelId)
    {
        lock (_gate)
        {
            if (!_channels.Remove(channelId, out var state)) return;
            if (state.ParentForumId is { } parent) RemoveForumTopic(parent, channelId);
            Persist();
        }
    }

    internal Guid[] ClearUnopenedForumTopics(Guid forumId, Guid? openedTopicId)
    {
        lock (_gate)
        {
            if (!_topicsByForum.Remove(forumId, out var topics)) return [];
            if (openedTopicId is { } opened && topics.Remove(opened)) AddForumTopic(forumId, opened);
            if (topics.Count == 0) return [];
            foreach (var topic in topics) _channels.Remove(topic);
            Persist();
            return [.. topics];
        }
    }

    private void AddForumTopic(Guid forumId, Guid channelId)
    {
        if (!_topicsByForum.TryGetValue(forumId, out var topics))
            _topicsByForum[forumId] = topics = [];
        topics.Add(channelId);
    }

    private void RemoveForumTopic(Guid forumId, Guid channelId)
    {
        var topics = _topicsByForum[forumId];
        topics.Remove(channelId);
        if (topics.Count == 0) _topicsByForum.Remove(forumId);
    }

    private void Persist()
    {
        if (_path is null) return;
        _dirty = true;
        if (_writing) return;
        _writing = true;
        _writer = Task.Run(WriteAsync);
    }

    private async Task WriteAsync()
    {
        while (true)
        {
            await Task.Delay(200).ConfigureAwait(false);
            string json;
            lock (_gate)
            {
                json = JsonSerializer.Serialize(_channels,
                    ClientCoreJsonContext.Default.DictionaryGuidLocalChannelReadState);
                _dirty = false;
            }

            var writeSucceeded = false;
            try
            {
                if (_fileAccess is not null)
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(json);
                    try
                    {
                        _fileAccess.Write(_path!, bytes);
                        writeSucceeded = true;
                    }
                    finally
                    {
                        System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
                    }
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path!))!);
                    await File.WriteAllTextAsync(_path + ".tmp", json).ConfigureAwait(false);
                    File.Move(_path + ".tmp", _path!, true);
                    writeSucceeded = true;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                ReportWriteFailure(exception);
            }
            if (writeSucceeded && _nextWriteFailureLogAt != 0)
            {
                // A successful write ends the current failure episode and restores first-failure reporting.
                _suppressedWriteFailures = 0;
                _nextWriteFailureLogAt = 0;
            }

            lock (_gate)
            {
                if (_dirty) continue;
                _writing = false;
                return;
            }
        }
    }

    private void ReportWriteFailure(Exception exception)
    {
        _suppressedWriteFailures++;
        var now = Environment.TickCount64;
        if (now < _nextWriteFailureLogAt) return;
        _nextWriteFailureLogAt = now + 60_000;

        ClientFailureDiagnostics.Record(exception, "Text.UnreadProgress", stage: "Save",
            failureCode: "LocalStateUnavailable", count: _suppressedWriteFailures);
        _suppressedWriteFailures = 0;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            return new ValueTask(_writer);
        }
    }
}

public sealed class LocalChannelReadState
{
    public Guid? ParentForumId { get; set; }
    public long ReadSequence { get; set; }
    public long EventSequence { get; set; }
    public HashSet<long> Unread { get; set; } = [];
    public HashSet<long> MentionedUnread { get; set; } = [];

    /// <summary>Latest edits seen through either stream, retained only for edited, unread topic messages.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<long, long>? ForumMentionVersions { get; set; }
}
