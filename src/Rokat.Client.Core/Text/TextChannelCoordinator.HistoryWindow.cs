namespace Rokat.Client.Core.Text;

/// <summary>Moves bounded history windows between memory, a session archive and authorized server pages.</summary>
public sealed partial class TextChannelCoordinator
{
    private readonly TextHistoryCacheOptions _historyCacheOptions;
    private readonly Dictionary<Guid, HistoryViewport> _historyViewports = [];
    private readonly Dictionary<Guid, HashSet<Guid>> _historyProtectedMessages = [];
    private Guid? _historyViewportChannel;
    private long _historyViewportGeneration;
    private long _historyUseCounter;
    private Task? _historyMaintenance;
    private bool _historyMaintenanceRequested;
    private bool _historyMaintenanceRunning;
    private readonly Dictionary<Guid, PrimaryHistorySnapshot> _historyPrimarySnapshots = [];

    /// <summary>Reports viewport identifiers without doing disk I/O or invoking callbacks on the caller's thread.</summary>
    public void SetHistoryViewport(Guid channelId, long firstSequence, long lastSequence,
        long? anchorSequence = null, bool followLatest = false)
    {
        lock (_scopeGate)
        {
            if (_disposed || channelId == Guid.Empty) return;
            var viewport = new HistoryViewport(firstSequence, lastSequence, anchorSequence, followLatest);
            if (_historyViewportChannel == channelId &&
                _historyViewports.GetValueOrDefault(channelId) == viewport) return;
            SelectHistoryViewportChannel(channelId);
            _historyViewports[channelId] = viewport;
            if (_history.TryGetValue(channelId, out var state)) state.LastUsed = ++_historyUseCounter;
            QueueHistoryMaintenance(channelId);
        }
    }

    /// <summary>Protects edit, reply and in-flight operation identifiers independently of UI collection ownership.</summary>
    public void SetHistoryProtectedMessages(Guid channelId, IReadOnlyCollection<Guid> messageIds)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        lock (_scopeGate)
        {
            if (_disposed) return;
            if (_historyProtectedMessages.TryGetValue(channelId, out var previous)
                    ? previous.SetEquals(messageIds)
                    : messageIds.Count == 0) return;
            if (messageIds.Count == 0) _historyProtectedMessages.Remove(channelId);
            else _historyProtectedMessages[channelId] = [.. messageIds];
            QueueHistoryMaintenance(channelId);
        }
    }

    public bool HasNewerHistory(Guid channelId)
    {
        lock (_scopeGate)
        {
            if (!_history.TryGetValue(channelId, out var state) || !state.Initialized) return false;
            var messages = GetHistoryMessageSource(channelId);
            return messages.Count > 0 && (!state.LatestMessageSequence.HasValue ||
                                          messages[^1].Sequence < state.LatestMessageSequence);
        }
    }

    /// <summary>Restores an already loaded scroll anchor from the session archive without changing read/replay cursors.</summary>
    public Task RestoreHistoryPositionAsync(Guid channelId, long anchorSequence,
        CancellationToken cancellationToken = default)
    {
        return RestoreHistoryWindowAsync(channelId, anchorSequence, false, cancellationToken);
    }

    public Task FollowLatestHistoryAsync(Guid channelId, CancellationToken cancellationToken = default)
    {
        return RestoreHistoryWindowAsync(channelId, long.MaxValue, true, cancellationToken);
    }

    /// <summary>Positions around an exact unread message without replacing the current window if it is absent.</summary>
    public Task RestoreUnreadHistoryPositionAsync(Guid channelId, long sequence, CancellationToken cancellationToken = default) =>
        RestoreHistoryWindowAsync(channelId, sequence, false, cancellationToken, requireUnreadMessage: true);

    private async Task RestoreHistoryWindowAsync(Guid channelId, long anchor, bool followLatest,
        CancellationToken cancellationToken, bool requireUnreadMessage = false)
    {
        long generation;
        lock (_scopeGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed || !IsReadableChannel(channelId)) return;
            generation = SelectHistoryViewportChannel(channelId);
        }

        await EnsureHistoryAsync(channelId, cancellationToken).ConfigureAwait(false);
        await MoveHistoryWindowAsync(channelId, anchor, followLatest, cancellationToken, generation, requireUnreadMessage)
            .ConfigureAwait(false);
    }

    private long SelectHistoryViewportChannel(Guid? channelId)
    {
        if (_historyViewportChannel == channelId) return _historyViewportGeneration;

        _historyViewportChannel = channelId;
        _historyViewportGeneration++;
        return _historyViewportGeneration;
    }

    private async Task MoveHistoryWindowAsync(Guid channelId, long anchor, bool followLatest,
        CancellationToken cancellationToken, long? viewportGeneration = null, bool requireUnreadMessage = false)
    {
        HistoryState state;
        lock (_scopeGate)
        {
            if (!OwnsViewport() || !IsReadableChannel(channelId) ||
                !_history.TryGetValue(channelId, out state!)) return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await state.Gate.WaitAsync(linked.Token).ConfigureAwait(false);
        bool moved;
        var unreadChanged = false;
        try
        {
            var missingAnchor = !followLatest && anchor is > 0 and < long.MaxValue && await Task.Run(() =>
            {
                lock (_scopeGate)
                {
                    linked.Token.ThrowIfCancellationRequested();
                    return OwnsViewport() && IsCurrentHistoryState(channelId, state) &&
                           _events.ReadCachedPage(channelId, anchor + 1, anchor - 1, 1)
                               .All(message => message.Sequence != anchor);
                }
            }, linked.Token).ConfigureAwait(false);
            if (missingAnchor)
            {
                var page = await _api.GetHistoryAsync(_serverAddress, _accessToken, channelId, anchor + 1,
                    HistoryPageSize, linked.Token).ConfigureAwait(false);
                ValidateHistoryCursor(page, anchor + 1);
                lock (_scopeGate)
                {
                    linked.Token.ThrowIfCancellationRequested();
                    if (!OwnsViewport() || !IsCurrentHistoryState(channelId, state)) return;
                    foreach (var message in page.Messages) _events.ReplaceMessage(message, page.CurrentSequence);
                    unreadChanged = ReconcileKnownUnread(channelId, page);
                    if (page.Messages.Count > 0) AddHistoryCoverage(state, page.Messages[0].Sequence, anchor + 1);
                    if (page is { HasMore: false, Messages.Count: > 0 })
                        state.OldestMessageSequence = page.Messages[0].Sequence;
                }
            }

            moved = await Task.Run(() =>
            {
                lock (_scopeGate)
                {
                    linked.Token.ThrowIfCancellationRequested();
                    if (!OwnsViewport() || !IsCurrentHistoryState(channelId, state)) return false;
                    var range = followLatest
                        ? state.Coverage.FirstOrDefault(range => range.Last == long.MaxValue)
                        : state.Coverage.FirstOrDefault(range => range.First <= anchor && range.Last > anchor);
                    var before = followLatest || anchor == long.MaxValue ? (long?)null : anchor + 1;
                    var lower = _events.ReadCachedPage(channelId, before,
                        range is { First: > 1 } ? range.First - 1 : null,
                        followLatest
                            ? _historyCacheOptions.MessagesPerChannel
                            : Math.Max(1, _historyCacheOptions.MessagesPerChannel / 2));
                    if (requireUnreadMessage && !lower.Any(message =>
                            message.ChannelId == channelId && message.Sequence == anchor &&
                            !message.IsDeleted && message.AuthorId != UserId)) return false;

                    var upper = followLatest
                        ? []
                        : _events.ReadCachedPage(channelId, range?.Last, anchor,
                            Math.Max(1, _historyCacheOptions.MessagesPerChannel - lower.Count), false);
                    foreach (var message in lower.Concat(upper)) _events.ReplaceMessage(message);
                    state.PrimaryMessages.Clear();
                    state.PrimaryMessages.UnionWith(lower.Concat(upper).Select(message => message.MessageId));
                    var retained = HistoryProtectedIds(channelId);
                    retained.UnionWith(lower.Concat(upper).Select(message => message.MessageId));
                    _events.RetainMessages(channelId, retained);
                    _historyViewports[channelId] = new HistoryViewport(anchor, anchor, anchor, followLatest);
                    state.LastUsed = ++_historyUseCounter;
                    TrimHistoryChannel(channelId, _historyCacheOptions.MessagesPerChannel);
                    _projections.Remove(channelId);
                    return true;
                }
            }, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            state.Gate.Release();
        }

        if (moved || unreadChanged) PublishHistoryChanged(channelId);

        return;

        bool OwnsViewport()
        {
            return !viewportGeneration.HasValue || viewportGeneration.Value == _historyViewportGeneration;
        }
    }

    public async Task LoadNewerHistoryAsync(Guid channelId, CancellationToken cancellationToken = default)
    {
        HistoryState state;
        long expectedAfter;
        lock (_scopeGate)
        {
            if (!IsReadableChannel(channelId) || !_history.TryGetValue(channelId, out state!)) return;
            expectedAfter = LastHistorySequence(channelId);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await state.Gate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            lock (_scopeGate)
            {
                if (!IsReadableChannel(channelId) || !ReferenceEquals(_history.GetValueOrDefault(channelId), state) ||
                    LastHistorySequence(channelId) != expectedAfter) return;
                state.Loading = true;
            }

            var cached = await Task.Run(() =>
            {
                lock (_scopeGate)
                {
                    return IsCurrentHistoryState(channelId, state)
                        ? ReadCoveredHistoryPage(channelId, state, expectedAfter, true)
                        : null;
                }
            }, linked.Token).ConfigureAwait(false);
            var page = cached ?? await _api.GetNewerHistoryAsync(_serverAddress, _accessToken, channelId,
                expectedAfter, HistoryPageSize, linked.Token).ConfigureAwait(false);
            if (page.Messages.Any(message => message.ChannelId != channelId || message.Sequence <= expectedAfter) ||
                (page.HasMore && (page.Messages.Count == 0 || page.NextAfter is not { } next || next <= expectedAfter)))
                throw new Transport.AppApiException(Transport.AppApiError.InvalidResponse);
            await Task.Run(() =>
            {
                lock (_scopeGate)
                {
                    if (!IsCurrentHistoryState(channelId, state)) return;
                    foreach (var message in page.Messages)
                        _events.ReplaceMessage(message, cached is null ? page.CurrentSequence : null);
                    if (cached is null) ReconcileKnownUnread(channelId, page);
                    state.PrimaryMessages.UnionWith(page.Messages.Select(message => message.MessageId));
                    AddHistoryCoverage(state, expectedAfter == long.MaxValue ? long.MaxValue : expectedAfter + 1,
                        page.HasMore ? page.Messages[^1].Sequence + 1 : long.MaxValue);
                    var anchor = page.Messages is [.., { Sequence: var sequence }] ? sequence : expectedAfter;
                    if (!page.HasMore)
                        state.LatestMessageSequence = Math.Max(state.LatestMessageSequence ?? 0, anchor);
                    state.LastUsed = ++_historyUseCounter;
                    ShiftHistoryViewport(channelId, anchor);
                    TrimHistoryChannel(channelId, _historyCacheOptions.MessagesPerChannel);
                }
            }, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_scopeGate)
            {
                state.Loading = false;
            }

            state.Gate.Release();
            PublishHistoryChanged(channelId);
        }
    }

    private bool IsCurrentHistoryState(Guid channelId, HistoryState state)
    {
        return !_disposed && !_lifetime.IsCancellationRequested && IsReadableChannel(channelId) &&
               ReferenceEquals(_history.GetValueOrDefault(channelId), state);
    }

    private HistoryResponse? ReadCoveredHistoryPage(Guid channelId, HistoryState state, long boundary, bool newer)
    {
        if (newer && boundary == long.MaxValue) return null;
        var coverage = state.Coverage.FirstOrDefault(range => newer
            ? range.First <= boundary + 1 && range.Last > boundary + 1
            : range.First < boundary && range.Last >= boundary);
        if (coverage is null) return null;
        var page = _events.ReadCachedPage(channelId, newer ? coverage.Last : boundary,
            newer ? boundary : coverage.First > 1 ? coverage.First - 1 : null, HistoryPageSize, !newer);
        if (page.Count == 0) return null;
        var hasMore = newer
            ? !state.LatestMessageSequence.HasValue || page[^1].Sequence < state.LatestMessageSequence
            : !state.OldestMessageSequence.HasValue || page[0].Sequence > state.OldestMessageSequence;
        return new HistoryResponse(page, hasMore, newer || !hasMore ? null : page[0].Sequence,
            _events.GetAppliedSequence(channelId),
            newer && hasMore ? page[^1].Sequence : null);
    }

    private static void AddHistoryCoverage(HistoryState state, long first, long last)
    {
        if (first >= last) return;
        var coverage = state.Coverage;
        var retainedCount = 0;
        for (var index = 0; index < coverage.Count; index++)
        {
            var existing = coverage[index];
            if (existing.Last < first || existing.First > last)
            {
                if (retainedCount != index) coverage[retainedCount] = existing;
                retainedCount++;
            }
            else
            {
                first = Math.Min(first, existing.First);
                last = Math.Max(last, existing.Last);
            }
        }

        coverage.RemoveRange(retainedCount, coverage.Count - retainedCount);
        coverage.Add(new HistoryCoverage(first, last));
    }

    private void ShiftHistoryViewport(Guid channelId, long anchor)
    {
        // The old visible edge remains protected until the view reports its actual new range.
        if (_historyViewports.TryGetValue(channelId, out var previous))
            _historyViewports[channelId] = previous with { Anchor = anchor, FollowLatest = false };
        else _historyViewports[channelId] = new HistoryViewport(anchor, anchor, anchor, false);
    }

    private void PublishHistoryChanged(Guid channelId)
    {
        CommitHistoryChanges(channelId);
        ChannelChanged?.Invoke(this, channelId);
    }

    private void CommitHistoryChanges(Guid channelId)
    {
        // An accepted attachment must be matched before maintenance can evict its message.
        ConfirmAttachmentSends(channelId);
        QueueHistoryMaintenance(channelId);
    }

    private void QueueHistoryMaintenance(Guid channelId)
    {
        lock (_scopeGate)
        {
            if (_disposed) return;
            if (_history.TryGetValue(channelId, out var state))
            {
                var hot = _events.GetMessages(channelId);
                if (hot is [.., { } latest])
                    state.LatestMessageSequence = Math.Max(state.LatestMessageSequence ?? 0, latest.Sequence);
                if (!_historyViewports.TryGetValue(channelId, out var viewport) || viewport.FollowLatest)
                    state.PrimaryMessages.UnionWith(hot.Select(message => message.MessageId));
            }

            _historyMaintenanceRequested = true;
            if (_historyMaintenanceRunning) return;
            _historyMaintenanceRunning = true;
            _historyMaintenance = Task.Run(MaintainHistoryCache);
        }
    }

    private void MaintainHistoryCache()
    {
        try
        {
            DrainHistoryMaintenance();
        }
        finally
        {
            lock (_scopeGate)
            {
                _historyMaintenanceRunning = !_disposed && _historyMaintenanceRequested;
                if (_historyMaintenanceRunning) _historyMaintenance = Task.Run(MaintainHistoryCache);
            }
        }
    }

    private void DrainHistoryMaintenance()
    {
        while (true)
        {
            List<Guid> changed = [];
            HashSet<Guid>? failed = null;
            Exception? archiveFailure = null;
            IReadOnlyList<Guid> scopes;
            lock (_scopeGate)
            {
                if (_disposed || !_historyMaintenanceRequested) return;

                _historyMaintenanceRequested = false;
                scopes = _events.GetMaterializedScopes();
            }
            foreach (var scope in scopes) TryTrim(scope, _historyCacheOptions.MessagesPerChannel);
            var total = scopes.Sum(_events.GetMaterializedCount);
            if (total > _historyCacheOptions.TotalMessages)
            {
                Guid[] ordered;
                lock (_scopeGate)
                    ordered = [.. scopes.OrderBy(scope => scope == _historyViewportChannel ? 1 : 0)
                        .ThenBy(scope => _history.GetValueOrDefault(scope)?.LastUsed ?? 0)];
                foreach (var scope in ordered)
                {
                    var before = _events.GetMaterializedCount(scope);
                    TryTrim(scope, Math.Max(0, before - (total - _historyCacheOptions.TotalMessages)));
                    total -= before - _events.GetMaterializedCount(scope);
                    if (total <= _historyCacheOptions.TotalMessages) break;
                }
            }

            if (archiveFailure is not null) OperationFailed?.Invoke(this, archiveFailure);
            foreach (var scope in changed.Distinct()) ChannelChanged?.Invoke(this, scope);

            continue;

            void TryTrim(Guid scope, int maximum)
            {
                if (failed?.Contains(scope) == true) return;
                try
                {
                    if (TrimHistoryInBackground(scope, maximum)) changed.Add(scope);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                                       InvalidDataException)
                {
                    // Keep the hot data for this scope and continue trimming other scopes.
                    (failed ??= []).Add(scope);
                    archiveFailure ??= exception;
                }
            }
        }
    }

    private bool TrimHistoryInBackground(Guid scope, int maximum)
    {
        HistoryTrimPlan? plan;
        TextEventApplier.SpillPlan? spill;
        lock (_scopeGate)
        {
            if (_disposed) return false;
            plan = PlanHistoryTrim(scope, maximum);
            if (plan is null) return false;
            spill = _events.PrepareSpill(scope, plan.Retained);
        }

        // Archive I/O must not hold the viewport or live message lock.
        var written = spill is null ? (long?)null : _events.WriteSpill(spill);
        lock (_scopeGate)
        {
            if (_disposed) return false;
            var current = _history.GetValueOrDefault(scope);
            if (!ReferenceEquals(current, plan.State) ||
                !ReferenceEquals(_events.GetMessages(scope), plan.HotSnapshot) ||
                _historyViewports.GetValueOrDefault(scope) != plan.Viewport ||
                (scope == _historyViewportChannel) != plan.Selected ||
                !HistoryProtectedIds(scope).SetEquals(plan.Protected) ||
                current is not null && !current.PrimaryMessages.SetEquals(plan.PrimaryBefore) ||
                spill is not null && (written is null || !_events.CommitSpill(spill, written.Value)))
            {
                _historyMaintenanceRequested = true;
                return false;
            }

            current?.PrimaryMessages.IntersectWith(plan.PrimaryAfter);
            _historyPrimarySnapshots.Remove(scope);
            _projections.Remove(scope);
            return true;
        }
    }

    private bool TrimHistoryChannel(Guid scope, int maximum)
    {
        var plan = PlanHistoryTrim(scope, maximum);
        if (plan is null) return false;
        _events.RetainMessages(scope, plan.Retained);
        plan.State?.PrimaryMessages.IntersectWith(plan.PrimaryAfter);
        _historyPrimarySnapshots.Remove(scope);
        _projections.Remove(scope);
        return true;
    }

    private HistoryTrimPlan? PlanHistoryTrim(Guid scope, int maximum)
    {
        var protectedIds = HistoryProtectedIds(scope);
        var viewport = _historyViewports.GetValueOrDefault(scope);
        var selected = scope == _historyViewportChannel;
        var hot = _events.GetMessages(scope);
        if (!_history.TryGetValue(scope, out var state) || !state.Initialized)
        {
            if (hot.Count <= maximum) return null;
            var centre = viewport?.Anchor ?? hot[^1].Sequence;
            var removed = hot.Where(message => !protectedIds.Contains(message.MessageId))
                .OrderByDescending(message => Math.Abs((double)message.Sequence - centre))
                .Take(Math.Max(0, hot.Count - maximum)).Select(message => message.MessageId).ToHashSet();
            if (removed.Count == 0) return null;
            HashSet<Guid> existingPrimary = state is null ? [] : [.. state.PrimaryMessages];
            return new HistoryTrimPlan(state, hot, viewport, selected, protectedIds, existingPrimary,
                hot.Where(message => !removed.Contains(message.MessageId)).Select(message => message.MessageId).ToHashSet(), existingPrimary);
        }

        // Primary identifiers always belong to hot memory. Most channels already
        // fit their budget; viewport reports must not rebuild their snapshots.
        if (state.PrimaryMessages.Count <= maximum && (hot.Count == state.PrimaryMessages.Count ||
                                                       hot.All(message =>
                                                           state.PrimaryMessages.Contains(message.MessageId) ||
                                                           protectedIds.Contains(message.MessageId))))
            return null;
        var primary = hot.Where(message => state.PrimaryMessages.Contains(message.MessageId)).ToArray();
        var anchor = viewport?.Anchor ?? long.MaxValue;
        var anchorIndex = Array.FindIndex(primary, message => message.Sequence >= anchor);
        if (anchorIndex < 0) anchorIndex = Math.Max(0, primary.Length - 1);
        var firstProtected = selected && viewport is { First: > 0 }
            ? Array.FindIndex(primary,
                message => message.Sequence >= viewport.First && message.Sequence <= viewport.Last)
            : -1;
        var lastProtected = selected && firstProtected >= 0
            ? Array.FindLastIndex(primary,
                message => message.Sequence >= viewport!.First && message.Sequence <= viewport.Last)
            : -1;
        var count = Math.Min(primary.Length,
            Math.Max(maximum, lastProtected - firstProtected + (firstProtected >= 0 ? 1 : 0)));
        var start = Math.Clamp(anchorIndex - count / 2, 0, Math.Max(0, primary.Length - count));
        if (viewport is { FollowLatest: true })
        {
            // The reported viewport still describes the old tail until the UI renders the new messages.
            start = primary.Length - count;
        }
        else if (firstProtected >= 0 && count > 0)
        {
            // Keep a contiguous slice containing the actual viewport. Distant protected
            // editors remain hot extras and never become pagination boundaries.
            if (anchorIndex > lastProtected) start = Math.Min(firstProtected, primary.Length - count);
            else if (anchorIndex < firstProtected) start = Math.Max(0, lastProtected - count + 1);
            else start = Math.Clamp(start, Math.Max(0, lastProtected - count + 1), firstProtected);
        }

        var primaryIds = primary.Skip(start).Take(count).Select(message => message.MessageId).ToHashSet();
        var changed = !state.PrimaryMessages.SetEquals(primaryIds);
        var retained = new HashSet<Guid>(primaryIds);
        retained.UnionWith(protectedIds);
        changed |= hot.Any(message => !retained.Contains(message.MessageId));
        return changed
            ? new HistoryTrimPlan(state, hot, viewport, selected, protectedIds, [.. state.PrimaryMessages], retained, primaryIds)
            : null;
    }

    private long? FirstHistorySequence(Guid scope) =>
        GetHistoryMessageSource(scope) is [{ Sequence: var first }, ..] ? first : null;

    private long LastHistorySequence(Guid scope) =>
        GetHistoryMessageSource(scope) is [.., { Sequence: var last }] ? last : 0;

    private IReadOnlyList<MessageDto> GetHistoryMessageSource(Guid scope)
    {
        var messages = _events.GetMessages(scope);
        if (!_history.TryGetValue(scope, out var state) || !state.Initialized ||
            messages.All(message => state.PrimaryMessages.Contains(message.MessageId))) return messages;
        if (_historyPrimarySnapshots.TryGetValue(scope, out var cached) && ReferenceEquals(cached.Source, messages) &&
            cached.Ids.SetEquals(state.PrimaryMessages)) return cached.Messages;
        if (cached is not null && cached.Ids.SetEquals(state.PrimaryMessages) &&
            messages.Where(message => state.PrimaryMessages.Contains(message.MessageId)).SequenceEqual(cached.Messages))
        {
            _historyPrimarySnapshots[scope] = cached with { Source = messages };
            return cached.Messages;
        }

        var result = messages.Where(message => state.PrimaryMessages.Contains(message.MessageId)).ToArray();
        _historyPrimarySnapshots[scope] =
            new PrimaryHistorySnapshot(messages, [.. state.PrimaryMessages], result);
        return result;
    }

    private HashSet<Guid> HistoryProtectedIds(Guid scope)
    {
        var protectedIds = _historyProtectedMessages.TryGetValue(scope, out var supplied)
            ? new HashSet<Guid>(supplied)
            : [];
        foreach (var change in _contentChanges.Where(pair => pair.Value.ChannelId == scope))
            protectedIds.Add(change.Key);
        foreach (var change in _reactionChanges.Where(pair => pair.Value.ChannelId == scope))
            protectedIds.Add(change.Key);
        return protectedIds;
    }

    private sealed record HistoryViewport(long First, long Last, long? Anchor, bool FollowLatest);

    private sealed record HistoryTrimPlan(HistoryState? State, IReadOnlyList<MessageDto> HotSnapshot,
        HistoryViewport? Viewport, bool Selected,
        HashSet<Guid> Protected, HashSet<Guid> PrimaryBefore, HashSet<Guid> Retained, HashSet<Guid> PrimaryAfter);

    private sealed record HistoryCoverage(long First, long Last);

    private sealed record PrimaryHistorySnapshot(
        IReadOnlyList<MessageDto> Source,
        HashSet<Guid> Ids,
        IReadOnlyList<MessageDto> Messages);
}
