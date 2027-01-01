using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Text;

/// <summary>Loads bounded history snapshots and older pages without blocking entry to the server.</summary>
public sealed partial class TextChannelCoordinator
{
    public const int HistoryPageSize = 20;
    private const int InitialHistoryPageSize = 2 * HistoryPageSize;
    private readonly Dictionary<Guid, HistoryState> _history = new();
    private readonly Dictionary<Guid, long> _forumSnapshotTails = [];
    private readonly Dictionary<Guid, HistoryState> _snapshotScopes = new();

    public void ClearHistoryCache()
    {
        Guid[] channels;
        lock (_scopeGate)
        {
            // In-flight page owners are rejected by their existing reference checks.
            _history.Clear();
            _snapshotScopes.Clear();
            ResetChatFeatureScopes();
            _events.ClearCachedMessages();
            _projections.Clear();
            _historyPrimarySnapshots.Clear();
            _historyViewports.Clear();
            _historyProtectedMessages.Clear();
            SelectHistoryViewportChannel(null);
            lock (_liveBufferGate)
            {
                foreach (var scope in _liveBuffer.Keys.ToArray())
                {
                    var through = Math.Max(_liveReplays.GetValueOrDefault(scope)?.ThroughSequence ?? 0,
                        _liveBuffer[scope].Keys.LastOrDefault());
                    ClearBufferedScope(scope);
                    _liveReplays[scope] = new LiveReplayRecovery { ThroughSequence = through };
                }
            }

            channels = [.. _channels.Keys];
        }

        foreach (var channel in channels) ChannelChanged?.Invoke(this, channel);
    }

    public bool HasInitialHistory(Guid channelId)
    {
        lock (_scopeGate)
        {
            return _history.TryGetValue(channelId, out var state) && state.Initialized;
        }
    }

    public bool HasMoreHistory(Guid channelId)
    {
        lock (_scopeGate)
        {
            if (!_history.TryGetValue(channelId, out var state) || !state.Initialized) return false;
            var first = FirstHistorySequence(channelId);
            return first.HasValue && (state.OldestMessageSequence.HasValue
                ? first > state.OldestMessageSequence
                : state.HasMore);
        }
    }

    public bool IsHistoryLoading(Guid channelId)
    {
        lock (_scopeGate)
        {
            return _history.TryGetValue(channelId, out var state) && state.Loading;
        }
    }

    private bool IsSnapshotLoading(Guid channelId)
    {
        lock (_scopeGate)
        {
            return _snapshotScopes.ContainsKey(channelId);
        }
    }

    public async Task EnsureHistoryAsync(Guid channelId, CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        bool restore;
        lock (_scopeGate)
        {
            restore = _history.TryGetValue(channelId, out var state) && state.Initialized &&
                      _events.GetMaterializedCount(channelId) == 0;
        }

        if (restore)
            await MoveHistoryWindowAsync(channelId, long.MaxValue, true, linked.Token)
                .ConfigureAwait(false);
        await LoadHistoryPageAsync(channelId, false, linked.Token).ConfigureAwait(false);
        // SnapshotRequired establishes its own baseline inside replay. Ordinary
        // history warm-up replays only activity since the existing unread cursor.
        if (_unread.GetEventSequence(channelId) < _events.GetAppliedSequence(channelId))
        {
            await ReplayChannelAsync(channelId, linked.Token).ConfigureAwait(false);
            PublishHistoryChanged(channelId);
        }

        await DrainLiveBufferAsync(linked.Token).ConfigureAwait(false);
    }

    public async Task LoadOlderHistoryAsync(Guid channelId, CancellationToken cancellationToken = default)
    {
        await LoadHistoryPageAsync(channelId, false, cancellationToken, true).ConfigureAwait(false);
        await DrainLiveBufferAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Loads history for the visible channel only; other channels load when selected.</summary>
    public async Task WarmHistoryAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Guid? visible;
        lock (_viewGate)
        {
            visible = _visibleChannel;
        }

        if (visible is not { } channelId || !IsChannelReadable(channelId) ||
            _channels.GetValueOrDefault(channelId)?.Type == ChannelType.Forum) return;

        try
        {
            await EnsureHistoryAsync(channelId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            OperationFailed?.Invoke(this, exception);
        }
    }

    private async Task<bool> LoadHistoryPageAsync(Guid channelId, bool reset, CancellationToken cancellationToken,
        bool older = false, long? rejectedEventCursor = null, long? replayGeneration = null, bool preserveUnread = false)
    {
        HistoryState state;
        long? expectedBefore;
        lock (_scopeGate)
        {
            // Forums carry event cursors, while message history belongs to their topics.
            if (!IsReadableChannel(channelId) ||
                _channels.GetValueOrDefault(channelId)?.Type == ChannelType.Forum) return false;
            if (!_history.TryGetValue(channelId, out state!)) _history[channelId] = state = new HistoryState();
            expectedBefore = older ? FirstHistorySequence(channelId) : state.Before;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await state.Gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            long? before;
            lock (_scopeGate)
            {
                if (!IsReadableChannel(channelId) ||
                    !ReferenceEquals(_history.GetValueOrDefault(channelId), state)) return false;
                if (!reset && ((!older && state.Initialized) || (older &&
                                                                 (!state.Initialized || !HasMoreHistory(channelId) ||
                                                                  FirstHistorySequence(channelId) != expectedBefore)))) return false;
                before = older ? expectedBefore : null;
                state.Loading = true;
                if (reset) state.MutationsDuringReset = [];
                if (!older) _snapshotScopes[channelId] = state;
            }

            if (!older) ChannelChanged?.Invoke(this, channelId);
            var cached = older && before.HasValue
                ? await Task.Run(() =>
                {
                    lock (_scopeGate)
                    {
                        return IsCurrentHistoryState(channelId, state)
                            ? ReadCoveredHistoryPage(channelId, state, before.Value, false)
                            : null;
                    }
                }, linked.Token).ConfigureAwait(false)
                : null;
            var (page, reactionSequences) = older
                ? (cached ?? await _api.GetHistoryAsync(_serverAddress, _accessToken, channelId, before,
                    HistoryPageSize, linked.Token).ConfigureAwait(false), null)
                : await LoadInitialHistoryAsync(channelId, linked.Token).ConfigureAwait(false);
            ValidateHistoryCursor(page, before);

            return await Task.Run(() =>
            {
                lock (_scopeGate)
                {
                    if ((replayGeneration is { } generation && generation != _connectionGeneration) ||
                        !IsReadableChannel(channelId) ||
                        !ReferenceEquals(_history.GetValueOrDefault(channelId), state)) return false;
                    var serverFirst = page.Messages.Count == 0 ? 1 : page.Messages[0].Sequence;
                    var coverageEnd = before ?? long.MaxValue;
                    if (older)
                    {
                        foreach (var message in page.Messages)
                            _events.ReplaceMessage(message, cached is null ? page.CurrentSequence : null);
                        if (page.Messages.Count > 0) ShiftHistoryViewport(channelId, page.Messages[0].Sequence);
                    }
                    else
                    {
                        var rollback = reset && page.CurrentSequence < rejectedEventCursor;
                        if (!rollback && state.ConfirmedDuringLoad is { Count: > 0 } confirmed)
                            page = MergeConfirmedTail(channelId, page, confirmed, out coverageEnd);

                        if (reset)
                        {
                            if (rollback)
                            {
                                ResetRolledBackScope(channelId, page.CurrentSequence);
                                _history[channelId] = state;
                            }
                            else
                            {
                                _events.ClearCachedMessages(channelId, state.MutationsDuringReset);
                            }

                            state.Coverage.Clear();
                            state.OldestMessageSequence = state.LatestMessageSequence = null;
                        }

                        _events.ReplaceHistory(channelId, page.Messages, page.CurrentSequence, reactionSequences);
                        if (reset)
                        {
                            state.DeferredSnapshotCreates = null;
                            state.SnapshotGap = !preserveUnread && !rollback && rejectedEventCursor is { } after
                                ? (Math.Max(after, _unread.GetEventSequence(channelId)), page.CurrentSequence)
                                : null;
                        }

                        // Ordinary history pages leave unread effects to replay. New topics and
                        // expired cursors must use the live events covered by this snapshot.
                        if (!preserveUnread && (rejectedEventCursor.HasValue ||
                            _channels.GetValueOrDefault(channelId)?.Type == ChannelType.ForumPost))
                            ReconcileSnapshotUnread(channelId, page);
                    }

                    if (cached is null && !preserveUnread) ReconcileKnownUnread(channelId, page);
                    state.Before = page.NextBefore;
                    state.HasMore = page.HasMore;
                    state.Initialized = true;
                    if (!older) state.PrimaryMessages.Clear();
                    state.PrimaryMessages.UnionWith(page.Messages.Select(message => message.MessageId));
                    state.LastUsed = ++_historyUseCounter;
                    if (page.Messages.Count > 0)
                    {
                        AddHistoryCoverage(state, serverFirst, coverageEnd);
                        if (!older) state.LatestMessageSequence = page.Messages[^1].Sequence;
                        if (!page.HasMore) state.OldestMessageSequence = serverFirst;
                    }
                    else if (!older)
                    {
                        state.LatestMessageSequence = state.OldestMessageSequence = 0;
                    }

                    TrimHistoryChannel(channelId, _historyCacheOptions.MessagesPerChannel);
                    return true;
                }
            }, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_scopeGate)
            {
                state.Loading = false;
                state.ConfirmedDuringLoad = null;
                state.MutationsDuringReset = null;
                if (!older && ReferenceEquals(_snapshotScopes.GetValueOrDefault(channelId), state))
                    _snapshotScopes.Remove(channelId);
            }

            state.Gate.Release();
            PublishHistoryChanged(channelId);
        }
    }

    /// <summary>Returns confirmed live events covered by a replacement snapshot in scope order.</summary>
    private ChannelEventDto[] BufferedSnapshotEvents(Guid channelId, long boundary)
    {
        var after = _unread.GetEventSequence(channelId);
        lock (_liveBufferGate)
            return _liveBuffer.TryGetValue(channelId, out var pending)
                ? [.. pending.Values.Select(item => item.Event)
                    .Where(item => item.ScopeSequence > after && item.ScopeSequence <= boundary)]
                : [];
    }

    /// <summary>Applies live messages covered by the snapshot before advancing its unread cursor.</summary>
    private void ReconcileSnapshotUnread(Guid channelId, HistoryResponse page)
    {
        foreach (var item in BufferedSnapshotEvents(channelId, page.CurrentSequence))
            if (item.Message is { } message)
                _unread.Apply(message, item.ScopeSequence, item.Type == ChannelEventType.MessageCreated);

        _unread.Advance(channelId, page.CurrentSequence);
    }

    /// <summary>Refreshes known unread messages from an authoritative page without treating older rows as new.</summary>
    private bool ReconcileKnownUnread(Guid channelId, HistoryResponse page, MessageDto? target = null)
    {
        var unread = _unread.GetUnread(channelId);
        var deferred = _history.GetValueOrDefault(channelId)?.DeferredSnapshotCreates;
        if (unread == 0 && deferred is not { Count: > 0 }) return false;
        var mentions = _unread.GetMentionUnread(channelId);
        foreach (var item in page.Messages) Reconcile(item.MessageId);
        if (target is not null) Reconcile(target.MessageId);
        return unread != _unread.GetUnread(channelId) || mentions != _unread.GetMentionUnread(channelId);

        void Reconcile(Guid id)
        {
            if (_events.GetMaterializedMessage(channelId, id) is { } current)
                _unread.Apply(current, created: deferred?.Remove(id) == true);
        }
    }

    /// <summary>Accounts for a live create that arrived after HTTP recovery had already passed its event.</summary>
    private bool ApplyLateSnapshotCreate(ChannelEventDto notice)
    {
        // A forum has no message page. Only its last confirmed event can be applied without
        // resurrecting an earlier topic or message that was deleted later in the gap.
        if (notice.Type == ChannelEventType.ForumChanged &&
            _forumSnapshotTails.TryGetValue(notice.ScopeId, out var tail) && notice.ScopeSequence == tail)
        {
            _forumSnapshotTails.Remove(notice.ScopeId);
            if (_events.GetAppliedSequence(notice.ScopeId) != tail) return false;
            ApplyForumActivity(notice, false);
            return true;
        }

        if (notice is not { Type: ChannelEventType.MessageCreated, Message: { } created } ||
            !_history.TryGetValue(notice.ScopeId, out var state) || state.SnapshotGap is not { } gap ||
            notice.ScopeSequence <= gap.After || notice.ScopeSequence > gap.Through ||
            created.ChannelId != notice.ScopeId) return false;

        // The snapshot may already contain an edit or deletion. Never restore stale content from the notice.
        if (_events.GetMaterializedMessage(notice.ScopeId, created.MessageId) is { } current)
            return current.Sequence == created.Sequence && _unread.Apply(current);

        // A late notice outside the loaded page only needs an identity until the user loads that page.
        var deferred = state.DeferredSnapshotCreates ??= [];
        if (deferred.Count < MaximumBufferedChannelEvents) deferred.Add(created.MessageId);
        return false;
    }

    private HistoryResponse MergeConfirmedTail(Guid channelId, HistoryResponse page, HashSet<Guid> confirmed,
        out long coverageEnd)
    {
        coverageEnd = long.MaxValue;
        var last = page.Messages.Count == 0 ? 0 : page.Messages[^1].Sequence;
        // Cache maintenance can archive a confirmation while the snapshot is in flight.
        var tail = confirmed.Select(id => _events.GetMessage(channelId, id)).OfType<MessageDto>()
            .Where(message => message.Sequence > last).OrderBy(message => message.Sequence).ToArray();
        if (tail.Length == 0) return page;

        if (tail[^1].Sequence - last != tail.Length) coverageEnd = last + 1;
        // Even consecutive message numbers can hide intermediate edits and deletions.
        // At least one creation followed this snapshot, so replay from its event cursor.
        lock (_liveBufferGate)
        {
            if (!_liveReplays.TryGetValue(channelId, out var recovery))
                _liveReplays[channelId] = recovery = new LiveReplayRecovery();
            var next = page.CurrentSequence == long.MaxValue ? long.MaxValue : page.CurrentSequence + 1;
            recovery.ThroughSequence = Math.Max(recovery.ThroughSequence, next);
        }

        return page with { Messages = [.. page.Messages, .. tail] };
    }

    private async Task<(HistoryResponse Page, IReadOnlyDictionary<Guid, long>? ReactionSequences)>
        LoadInitialHistoryAsync(Guid channelId, CancellationToken cancellationToken)
    {
        try
        {
            return (await _api.GetHistoryAsync(_serverAddress, _accessToken, channelId, null,
                InitialHistoryPageSize, cancellationToken).ConfigureAwait(false), null);
        }
        catch (AppApiException exception) when (exception.IsResponseTooLarge)
        {
            // Keep the response byte limit. Apply both smaller pages together, with their own reaction watermarks.
            var latest = await _api.GetHistoryAsync(_serverAddress, _accessToken, channelId, null,
                HistoryPageSize, cancellationToken).ConfigureAwait(false);
            ValidateHistoryCursor(latest, null);
            if (!latest.HasMore) return (latest, null);

            var previous = await _api.GetHistoryAsync(_serverAddress, _accessToken, channelId, latest.NextBefore,
                HistoryPageSize, cancellationToken).ConfigureAwait(false);
            ValidateHistoryCursor(previous, latest.NextBefore);
            var reactionSequences = latest.Messages.ToDictionary(message => message.MessageId, _ => latest.CurrentSequence);
            foreach (var message in previous.Messages)
                reactionSequences.TryAdd(message.MessageId, previous.CurrentSequence);
            return (latest with
            {
                Messages = (MessageDto[])[.. previous.Messages, .. latest.Messages],
                HasMore = previous.HasMore,
                NextBefore = previous.NextBefore
            }, reactionSequences);
        }
    }

    private static void ValidateHistoryCursor(HistoryResponse page, long? before)
    {
        if (page.HasMore && (page.Messages.Count == 0 || page.NextBefore is not { } next ||
                             (before is { } cursor && next >= cursor)))
            throw new AppApiException(AppApiError.InvalidResponse);
    }

    /// <summary>Serializes one channel's page requests and keeps its backward cursor separate from replay.</summary>
    private sealed class HistoryState
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public bool Initialized { get; set; }
        public bool Loading { get; set; }
        public bool HasMore { get; set; }
        public long? Before { get; set; }
        public long? OldestMessageSequence { get; set; }
        public long? LatestMessageSequence { get; set; }
        public (long After, long Through)? SnapshotGap { get; set; }
        public HashSet<Guid>? DeferredSnapshotCreates { get; set; }
        public long LastUsed { get; set; }
        public List<HistoryCoverage> Coverage { get; } = [];
        public HashSet<Guid> PrimaryMessages { get; } = [];
        public HashSet<Guid>? ConfirmedDuringLoad { get; set; }
        public HashSet<Guid>? MutationsDuringReset { get; set; }
    }
}
