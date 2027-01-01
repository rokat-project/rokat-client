using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Text;

/// <summary>Hydrates safe poll invalidations with personal snapshots and locates pinned messages in bounded history pages.</summary>
public sealed partial class TextChannelCoordinator
{
    private readonly Dictionary<Guid, ChatFeatureScope> _chatFeatureScopes = [];
    private readonly HashSet<Task> _chatFeatureTasks = [];

    public event Action<TextChannelCoordinator, Guid>? PinsChanged;
    public event Action<TextChannelCoordinator, MessageDto>? MessageContentChanged;

    /// <summary>Merges an authorized mutation response without advancing the durable event cursor.</summary>
    public void MergeMessageSnapshot(MessageDto message)
    {
        ArgumentNullException.ThrowIfNull(message);
        lock (_scopeGate)
        {
            if (_disposed || _sessionRevocationReason is not null || !IsReadableChannel(message.ChannelId)) return;
            if (MergeConfirmedMutation(message)) PublishHistoryChanged(message.ChannelId);
        }
    }

    /// <summary>Loads the target and one nearby history page without walking all preceding pages or moving the replay cursor.</summary>
    public async Task<MessageDto?> LoadMessageContextAsync(Guid channelId, Guid messageId,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ChatFeatureScope owner;
        long viewportGeneration;
        lock (_scopeGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsReadableChannel(channelId) || _sessionRevocationReason is not null) return null;
            viewportGeneration = SelectHistoryViewportChannel(channelId);
            owner = GetChatFeatureScope(channelId);
            owner.ActiveOperations++;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, owner.Token);
        try
        {
            await EnsureHistoryAsync(channelId, linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            var message = await _api
                .GetMessageAsync(_serverAddress, owner.AccessToken, channelId, messageId, linked.Token)
                .ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            if (message.ChannelId != channelId || message.MessageId != messageId || message.Sequence < 1)
                throw new AppApiException(AppApiError.InvalidResponse);
            var before = message.Sequence > long.MaxValue - HistoryPageSize / 2 - 1
                ? long.MaxValue
                : message.Sequence + HistoryPageSize / 2 + 1;
            var page = await _api.GetHistoryAsync(_serverAddress, owner.AccessToken, channelId, before,
                HistoryPageSize, linked.Token).ConfigureAwait(false);
            lock (_scopeGate)
            {
                linked.Token.ThrowIfCancellationRequested();
                if (!IsCurrentChatFeatureScope(channelId, owner)) return null;
                foreach (var nearby in page.Messages.Where(item => item.ChannelId == channelId))
                    _events.ReplaceMessage(nearby, page.CurrentSequence);
                _events.ReplaceMessage(message);
                ReconcileKnownUnread(channelId, page, message);
                if (_history.TryGetValue(channelId, out var state))
                {
                    if (page.Messages.Count > 0) AddHistoryCoverage(state, page.Messages[0].Sequence, before);
                    if (page is { HasMore: false, Messages.Count: > 0 })
                        state.OldestMessageSequence = page.Messages[0].Sequence;
                }
            }

            await MoveHistoryWindowAsync(channelId, message.Sequence, false, linked.Token, viewportGeneration)
                .ConfigureAwait(false);
            lock (_scopeGate)
            {
                return IsCurrentChatFeatureScope(channelId, owner) ? _events.GetMessage(channelId, messageId) : null;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested &&
                                                 owner.Cancellation.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            lock (_scopeGate)
            {
                ReleaseChatFeatureOperation(owner);
            }
        }
    }

    private void OnChatFeatureEventApplied(ChannelEventDto notice)
    {
        if (notice.Type is ChannelEventType.MessageEdited or ChannelEventType.MessageDeleted &&
            notice.Message is { } changed)
            MessageContentChanged?.Invoke(this, changed);
        var messageId = notice.Type == ChannelEventType.PollChanged ? notice.RelatedMessageId :
            notice.Message is { Kind: MessageKind.Poll, IsDeleted: false, Poll: null } message ? message.MessageId :
            null;
        var pinsChanged = notice.Type == ChannelEventType.PinsChanged;
        if (messageId is not null || pinsChanged) QueueChatFeatureRefresh(notice.ScopeId, messageId, pinsChanged);
    }

    private void RefreshCachedChatFeatures()
    {
        foreach (var channel in _channels.Values.Where(item => HasChat(item) && item.CanRead))
        {
            foreach (var message in _events.GetMessages(channel.Id)
                         .Where(item => item is { Kind: MessageKind.Poll, IsDeleted: false }))
                QueueChatFeatureRefresh(channel.Id, message.MessageId, false);
            QueueChatFeatureRefresh(channel.Id, null, true);
        }
    }

    private ChatFeatureScope GetChatFeatureScope(Guid channelId)
    {
        if (_chatFeatureScopes.TryGetValue(channelId, out var owner) &&
            owner.ConnectionGeneration == _connectionGeneration)
            return owner;
        CancelChatFeatureScope(channelId);
        return _chatFeatureScopes[channelId] = new ChatFeatureScope(_accessToken, _connectionGeneration,
            CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token));
    }

    private bool IsCurrentChatFeatureScope(Guid channelId, ChatFeatureScope owner)
    {
        return !_disposed && _sessionRevocationReason is null && !owner.Cancellation.IsCancellationRequested &&
               owner.ConnectionGeneration == _connectionGeneration && IsReadableChannel(channelId) &&
               ReferenceEquals(_chatFeatureScopes.GetValueOrDefault(channelId), owner);
    }

    private void QueueChatFeatureRefresh(Guid channelId, Guid? messageId, bool pinsChanged)
    {
        lock (_scopeGate)
        {
            if (_disposed || _sessionRevocationReason is not null || !IsReadableChannel(channelId)) return;
            var owner = GetChatFeatureScope(channelId);
            if (messageId is { } id && id != Guid.Empty) owner.PendingMessages.Add(id);
            owner.PinsPending |= pinsChanged;
            if (owner.Running) return;
            owner.Running = true;
            owner.ActiveOperations++;
            var revision = ++owner.WorkerRevision;
            var task = Task.Run(() => RefreshChatFeaturesAsync(channelId, owner, revision));
            _chatFeatureTasks.Add(task);
            _ = RetireChatFeatureRefreshAsync(task);
        }
    }

    private async Task RefreshChatFeaturesAsync(Guid channelId, ChatFeatureScope owner, long revision)
    {
        try
        {
            while (true)
            {
                Guid[] messages;
                lock (_scopeGate)
                {
                    if (!IsCurrentChatFeatureScope(channelId, owner)) return;
                    messages = [.. owner.PendingMessages];
                    owner.PendingMessages.Clear();
                    if (owner.PinsPending)
                    {
                        owner.PinsPending = false;
                        PinsChanged?.Invoke(this, channelId);
                    }

                    if (messages.Length == 0)
                    {
                        owner.Running = false;
                        return;
                    }
                }

                foreach (var id in messages)
                    try
                    {
                        var message = await _api
                            .GetMessageAsync(_serverAddress, owner.AccessToken, channelId, id, owner.Token)
                            .ConfigureAwait(false);
                        lock (_scopeGate)
                        {
                            if (!IsCurrentChatFeatureScope(channelId, owner)) return;
                            if (message.ChannelId != channelId || message.MessageId != id)
                                throw new AppApiException(AppApiError.InvalidResponse);
                            if (MergeConfirmedMutation(message)) PublishHistoryChanged(channelId);
                        }
                    }
                    catch (OperationCanceledException) when (owner.Cancellation.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception exception)
                    {
                        lock (_scopeGate)
                        {
                            if (IsCurrentChatFeatureScope(channelId, owner))
                                OperationFailed?.Invoke(this, exception);
                        }
                    }
            }
        }
        finally
        {
            lock (_scopeGate)
            {
                if (owner.WorkerRevision == revision) owner.Running = false;
                ReleaseChatFeatureOperation(owner);
            }
        }
    }

    private async Task RetireChatFeatureRefreshAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            lock (_scopeGate)
            {
                if (!_disposed && _sessionRevocationReason is null)
                    OperationFailed?.Invoke(this, exception);
            }
        }
        finally
        {
            lock (_scopeGate)
            {
                _chatFeatureTasks.Remove(task);
            }
        }
    }

    private void CancelChatFeatureScope(Guid channelId)
    {
        if (!_chatFeatureScopes.Remove(channelId, out var owner)) return;
        owner.Cancellation.Cancel();
        owner.PendingMessages.Clear();
        if (owner.ActiveOperations == 0) owner.Cancellation.Dispose();
    }

    private static void ReleaseChatFeatureOperation(ChatFeatureScope owner)
    {
        owner.ActiveOperations--;
        if (owner is { ActiveOperations: 0, Cancellation.IsCancellationRequested: true }) owner.Cancellation.Dispose();
    }

    private void ResetChatFeatureScopes()
    {
        foreach (var channel in _chatFeatureScopes.Keys.ToArray()) CancelChatFeatureScope(channel);
    }

    private async Task JoinChatFeatureRefreshesAsync()
    {
        Task[] tasks;
        lock (_scopeGate)
        {
            tasks = [.. _chatFeatureTasks];
        }

        // RetireChatFeatureRefreshAsync owns error reporting. Disposal only waits for completion.
        foreach (var task in tasks)
            await task.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>Owns one credential and scope generation and coalesces refresh requests until its access is invalidated.</summary>
    private sealed class ChatFeatureScope(
        string accessToken,
        long connectionGeneration,
        CancellationTokenSource cancellation)
    {
        public string AccessToken { get; } = accessToken;
        public long ConnectionGeneration { get; } = connectionGeneration;
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public CancellationToken Token { get; } = cancellation.Token;
        public HashSet<Guid> PendingMessages { get; } = [];
        public bool PinsPending { get; set; }
        public bool Running { get; set; }
        public int ActiveOperations { get; set; }
        public long WorkerRevision { get; set; }
    }
}
