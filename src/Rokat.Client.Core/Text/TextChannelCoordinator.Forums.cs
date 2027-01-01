using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Text;

/// <summary>Admits one opened topic to the existing history and replay machinery without loading the forum archive.</summary>
public sealed partial class TextChannelCoordinator
{
    // Serialize topic lease repair with the final unsubscribe. Keep repair independent of the
    // connection gate so credential rotation can still retire an in-flight heartbeat.
    private readonly SemaphoreSlim _topicLeaseGate = new(1, 1);

    private async Task EnterTopicChangeAsync(CancellationToken token)
    {
        await _topicLeaseGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _connectionGate.WaitAsync(token).ConfigureAwait(false);
        }
        catch
        {
            _topicLeaseGate.Release();
            throw;
        }
    }

    private void ExitTopicChange()
    {
        _topicLeaseGate.Release();
        _connectionGate.Release();
    }

    private Guid? _openedForumPost;
    private readonly Dictionary<Guid, HashSet<Guid>> _retiredForumPosts = [];
    public event Action<TextChannelCoordinator, Guid, Guid?>? ForumChanged;

    private void ApplyForumActivity(ChannelEventDto notice, bool live)
    {
        if (!_channels.TryGetValue(notice.ScopeId, out var parent) || parent.Type != ChannelType.Forum ||
            !parent.CanRead || !parent.Permissions.HasFlag(ChannelPermission.ReadForumHistory)) return;
        if (notice is { ForumPostDeleted: true, ForumPostId: { } deletedPost })
        {
            if (_channels.TryGetValue(deletedPost, out var known) &&
                (known.Type != ChannelType.ForumPost || known.CategoryId != parent.Id)) return;
            var wasKnown = known is not null ||
                           _retiredForumPosts.TryGetValue(parent.Id, out var retired) && retired.Contains(deletedPost);
            ForgetRetiredForumPost(notice.ScopeId, deletedPost);
            _notifications.RemoveParentScope(Context, deletedPost);
            if (wasKnown) ForgetDeletedScope(deletedPost);
            else ResetScopeProfile(deletedPost, deleted: true);
            if (_openedForumPost == deletedPost) _openedForumPost = null;
            _channels.TryRemove(deletedPost, out _);
            InvalidateScope(deletedPost);
        }
        else if (notice.Message is { } message && notice.ForumPostId == message.ChannelId)
        {
            _notifications.SetParentScope(Context, message.ChannelId, parent.Id);
            var wasUnread = _unread.ApplyForumMessage(message, parent.Id);
            if (live && wasUnread) NotifyLiveMessage(message, notice.NotificationTarget);
        }
        else if (notice is { Message: null, ForumPostId: { } topic, ForumMessageMentions: { } mentions })
        {
            _unread.ApplyForumMentions(parent.Id, topic, mentions);
        }

        ForumChanged?.Invoke(this, parent.Id, notice.ForumPostId);
    }

    public Task OpenForumPostAsync(ForumPostDto post, CancellationToken cancellationToken = default) =>
        OpenForumPostAsync(post, null, cancellationToken);

    /// <summary>
    /// Prepares the new topic while keeping the previous one live. A selection owner can dispatch
    /// the commit and publish its selection in one turn, or cancel before releasing the old history.
    /// </summary>
    public async Task OpenForumPostAsync(ForumPostDto post, Func<Action, CancellationToken, Task>? dispatchCommit,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (post.Scope.Type != ChannelType.ForumPost || post.Scope.Id != post.Id ||
            post.Scope.CategoryId != post.ForumId || !post.Scope.CanRead)
            throw new AppApiException(AppApiError.InvalidResponse);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await EnterTopicChangeAsync(linked.Token).ConfigureAwait(false);
        try
        {
            Guid? previous;
            long generation;
            lock (_scopeGate)
            {
                RequireReadableForum(post.ForumId);
                previous = _openedForumPost;
                generation = _connectionGeneration;
                // Stage the new projection for history and live delivery. Until its replay succeeds,
                // the visible topic must still receive messages and remain the reconnect target.
                _invalidatedScopes.TryRemove(post.Id, out _);
                ForgetRetiredForumPost(post.ForumId, post.Id);
                _channels[post.Id] = post.Scope;
                _notifications.SetParentScope(Context, post.Id, post.ForumId);
                _unread.EnsureInitialized(post.Id);
                _unread.SetForumParent(post.Id, post.ForumId);
            }

            var leaving = previous == post.Id ? null : previous;
            var attempted = false;
            var unsubscribed = false;
            var committed = false;
            try
            {
                await EnsureHistoryAsync(post.Id, linked.Token).ConfigureAwait(false);
                lock (_scopeGate) RequireStagedTopic(post, generation);
                attempted = true;
                await SubscribeAndReplayChannelAsync(post.Id, linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                if (leaving is { } old)
                {
                    lock (_scopeGate) RequireStagedTopic(post, generation);
                    // Wait for the acknowledgement even on cancellation. A confirmed removal
                    // requires restoring the previous subscription before returning to the UI.
                    await UnsubscribeForumTopicAsync(old, _lifetime.Token).ConfigureAwait(false);
                    unsubscribed = true;
                }

                if (dispatchCommit is null) Commit();
                else await dispatchCommit(Commit, linked.Token).ConfigureAwait(false);
                if (!committed) throw new InvalidOperationException("The topic selection was not committed.");
            }
            catch when (!committed && previous != post.Id)
            {
                lock (_scopeGate)
                    if (_channels.TryRemove(post.Id, out var staged))
                        RetireForumSubscription(post.Id, staged.CategoryId);

                // A missing acknowledgement does not prove the server rejected the subscription.
                if (attempted)
                    await RollbackForumSubscriptionAsync(post.Id, unsubscribed ? leaving : null, generation)
                        .ConfigureAwait(false);
                throw;
            }

            SnapshotChanged?.Invoke(this);

            void Commit()
            {
                lock (_scopeGate)
                {
                    if (committed) throw new InvalidOperationException("The topic selection was already committed.");
                    linked.Token.ThrowIfCancellationRequested();
                    RequireStagedTopic(post, generation);
                    _openedForumPost = post.Id;
                    committed = true;
                    if (leaving is { } retired && _channels.TryRemove(retired, out var topic))
                        RetireForumSubscription(retired, topic.CategoryId);
                }
            }
        }
        finally
        {
            ExitTopicChange();
        }
    }

    private void RequireStagedTopic(ForumPostDto post, long generation)
    {
        ThrowIfSessionRevoked();
        ThrowIfConnectionChanged(generation);
        RequireReadableForum(post.ForumId);
        if (!IsReadableChannel(post.Id))
            throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.ChannelNotFound);
    }

    private async Task RollbackForumSubscriptionAsync(Guid id, Guid? released, long generation)
    {
        // An earlier unsubscribe timeout may already have scheduled recovery. We still own
        // the connection gate, so this best-effort release cannot reach a replacement hub.
        if (_lifetime.IsCancellationRequested || _sessionRevocationReason is not null) return;
        // Do not make a pending reconnect wait for another full command deadline.
        using var cleanup = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        cleanup.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            await _realtime.UnsubscribeChannelAsync(new UnsubscribeChannelRequest(Guid.NewGuid(), id), cleanup.Token)
                .ConfigureAwait(false);
            if (released is not { } previous) return;
            lock (_scopeGate)
            {
                if (_openedForumPost != previous || !IsCurrentPresenceOperation(previous, generation)) return;
            }

            // Reuse the existing history and viewport. Replay covers events missed between leases.
            await SubscribeAndReplayChannelAsync(previous, cleanup.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (!_lifetime.IsCancellationRequested) StartRecovery(generation);
        }
    }

    /// <summary>Refreshes the active topic without reopening its subscription or resetting pending work.</summary>
    public bool TryUpdateOpenedForumPost(ForumPostDto post, long bootstrapRevision)
    {
        lock (_scopeGate)
        {
            var scope = post.Scope;
            if (_openedForumPost != post.Id || _sessionRevocationReason is not null ||
                !IsReadableChannel(post.Id) || !IsReadableChannel(post.ForumId) ||
                scope.Type != ChannelType.ForumPost || scope.Id != post.Id || scope.CategoryId != post.ForumId ||
                !scope.CanRead || !_channels[post.ForumId].Permissions.HasFlag(ChannelPermission.ReadForumHistory))
                return false;

            var current = _channels[post.Id];
            if (current.CategoryId != post.ForumId || current.Version > scope.Version) return false;
            // A role change can replace effective permissions without changing the topic version.
            if (bootstrapRevision != _bootstrapRevision &&
                (current.Permissions != scope.Permissions || current.CanSend != scope.CanSend)) return false;

            _channels[post.Id] = scope;
            return true;
        }
    }

    public async Task CloseForumPostAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await EnterTopicChangeAsync(linked.Token).ConfigureAwait(false);
        try
        {
            Guid id;
            lock (_scopeGate)
            {
                if (_openedForumPost is not { } current) return;
                id = current;
                _openedForumPost = null;
                _channels.TryRemove(id, out var topic);
                RetireForumSubscription(id, topic?.CategoryId);
            }

            await UnsubscribeForumTopicAsync(id, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            ExitTopicChange();
        }
    }

    /// <summary>
    /// Allows local composer state to survive a normal topic switch. Reading or sending still requires
    /// an active, readable channel. A revoked forum cannot retain the reply target of a closed topic.
    /// </summary>
    public bool CanRetainChannelDraft(Guid scope)
    {
        lock (_scopeGate)
        {
            if (_disposed || _sessionRevocationReason is not null || _lifetime.IsCancellationRequested) return false;
            if (IsReadableChannel(scope)) return true;
            foreach (var (forum, posts) in _retiredForumPosts)
                if (posts.Contains(scope) && IsReadableChannel(forum) &&
                    _channels[forum].Permissions.HasFlag(ChannelPermission.ReadForumHistory))
                    return true;
            return false;
        }
    }

    // Closing a topic releases its local projection without revoking access to drafts or uploads.
    private void RetireForumSubscription(Guid scope, Guid? parent)
    {
        if (parent is { } forum)
        {
            if (!_retiredForumPosts.TryGetValue(forum, out var posts)) _retiredForumPosts[forum] = posts = [];
            posts.Add(scope);
        }
        _invalidatedScopes[scope] = 0;
        ClearScopeProjection(scope, true);
        ChannelChanged?.Invoke(this, scope);
    }

    private void RevokeRetiredForumPosts(Guid scope)
    {
        if (!_retiredForumPosts.Remove(scope, out var posts)) return;
        foreach (var post in posts) InvalidateScopeCore(post);
    }

    private void ForgetRetiredForumPost(Guid forum, Guid post)
    {
        if (!_retiredForumPosts.TryGetValue(forum, out var posts)) return;
        posts.Remove(post);
        if (posts.Count == 0) _retiredForumPosts.Remove(forum);
    }

    private void RequireReadableForum(Guid forumId)
    {
        if (!IsReadableChannel(forumId) ||
            !_channels[forumId].Permissions.HasFlag(ChannelPermission.ReadForumHistory))
            throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.Forbidden);
    }

    private async Task UnsubscribeForumTopicAsync(Guid topicId, CancellationToken cancellationToken)
    {
        try
        {
            await _realtime.UnsubscribeChannelAsync(new UnsubscribeChannelRequest(Guid.NewGuid(), topicId),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AppApiException error) when (error.Code is AppApiError.Timeout or AppApiError.Unreachable &&
                                            !_lifetime.IsCancellationRequested)
        {
            // The server may have dropped the subscription before the reply was lost.
            // Rebuild subscriptions and replay using the last committed open topic.
            OnConnectionStateChanged(false);
            throw;
        }
    }

    private async Task<BootstrapResponse> RestoreForumScopeAsync(BootstrapResponse snapshot, CancellationToken token)
    {
        Guid? opened;
        lock (_scopeGate)
        {
            opened = _openedForumPost;
        }

        if (opened is not { } id || _api is not IForumApi forums) return snapshot;
        try
        {
            var post = await forums.GetForumPostAsync(_serverAddress, _accessToken, id, token).ConfigureAwait(false);
            var parent = snapshot.Channels.FirstOrDefault(x => x.Id == post.ForumId);
            if (parent?.CanRead != true || !parent.Permissions.HasFlag(ChannelPermission.ReadForumHistory) ||
                !post.Scope.CanRead) return snapshot;
            _notifications.SetParentScope(Context, post.Id, post.ForumId);
            return snapshot with
            {
                Channels = (ChannelSummary[])[.. snapshot.Channels.Where(x => x.Id != id), post.Scope]
            };
        }
        catch (AppApiException error) when (error.StatusCode is 403 or 404 ||
                                            error.ServerCode is ApiErrorCodes.Forbidden
                                                or ApiErrorCodes.ChannelNotFound)
        {
            lock (_scopeGate)
            {
                _openedForumPost = null;
            }

            return snapshot;
        }
    }
}
