using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.DirectMessages;
using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;
using Rokat.Client.Transport.Realtime;
using Serilog;
using Serilog.Events;
using HttpAppApi = Rokat.Client.Transport.Http.HttpAppApi;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Owns local transactions, authorization context, background replay and outbox progress for one inbox.</summary>
internal sealed partial class DirectMessageInbox
{
    private const int RetentionDays = 7;
    private static readonly TimeSpan Retention = TimeSpan.FromDays(RetentionDays);
    private static readonly TimeSpan SlowSyncThreshold = TimeSpan.FromSeconds(45);
    private readonly Guid _instanceId;
    private readonly Guid _profileId;
    private readonly DirectMessageLocalStore _store;
    private readonly HttpAppApi _api;
    private readonly TimeProvider _deliveryClock;
    private readonly ILogger _logger;
    private readonly Lock _syncWatchdogGate = new();
    private readonly Lock _contextGate = new();
    private volatile string _syncStage = "Waiting";
    private Timer? _syncWatchdog;
    private long _syncMonitorStartedAt;
    private string? _slowSyncStage;
    private (string Stage, Type Error, AppApiError? ApiError, int? Status)? _lastSyncFailure;
    private (Type Error, AppApiError? ApiError, int? Status)? _lastWatchFailure;
    private readonly Action _changed;
    private readonly Action<DirectConversationKey> _transferChanged;
    private readonly Action<DirectMessageArrival> _received;
    private readonly Action<DirectConversationKey> _conversationDeleted;
    private readonly Action<DirectCallSignalArrival>? _callSignal;
    private readonly CancellationToken _lifetime;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DirectMessagePeerDto> _directories = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _blockRefresh = new();

    private readonly Channel<bool> _wakeups = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true
    });

    private DirectInboxState _state;
    private volatile ServerContext? _context;
    private ServerContext? _transientlyDetachedContext;
    private volatile SignalRDirectMessageClient? _hub;
    private volatile bool _activationRequired;
    private readonly string? _storageError;
    private readonly Func<string, string> _getText;
    private volatile DirectInboxState _publishedState;
    private DirectInboxState? _batchOriginal;
    private bool _batchDirty;
    private readonly List<DirectMessageArrival> _batchArrivals = [];
    private DateTimeOffset? _lastLocalOperationUtc;
    private int _deliveryRequested = 1;
    private long _nextDelivery;

    public DirectMessageInbox(Guid instanceId, Guid profileId, DirectInboxState initial, DirectMessageLocalStore store,
        HttpAppApi api, ILogger logger, Action changed, Action<DirectConversationKey> transferChanged,
        Action<DirectMessageArrival> received, Action<DirectConversationKey> conversationDeleted,
        CancellationToken lifetime, string? storageError = null, Action<DirectCallSignalArrival>? callSignal = null,
        Func<string, string>? getText = null,
        Action<DirectMessageInbox, DirectInvitationNotice>? invitationChanged = null,
        TimeProvider? deliveryClock = null)
    {
        _instanceId = instanceId;
        _profileId = profileId;
        _state = initial;
        _publishedState = initial;
        _lastLocalOperationUtc = initial.Conversations.Values.SelectMany(item => item.Operations)
            .Where(item => item.AuthorId == profileId).Select(item => (DateTimeOffset?)item.CreatedUtc)
            .Concat(initial.Outbox.Where(item => item.Operation.AuthorId == profileId)
                .Select(item => (DateTimeOffset?)item.Operation.CreatedUtc)).Max();
        _store = store;
        _api = api;
        _deliveryClock = deliveryClock ?? TimeProvider.System;
        _logger = logger;
        _changed = changed;
        _transferChanged = transferChanged;
        _received = received;
        _conversationDeleted = conversationDeleted;
        _callSignal = callSignal;
        _lifetime = lifetime;
        _storageError = storageError;
        _getText = getText ?? (key => key);
        _invitationChanged = invitationChanged;
        RestorePendingCalls(initial);
        Completion = Task.Run(() => RunAsync(lifetime), CancellationToken.None);
    }

    public Task Completion { get; }
    internal Guid InboxId => _publishedState.InboxId;
    internal Func<bool>? IsCallActive { get; init; }

    public IEnumerable<DirectConversationOverview> Conversations
    {
        get
        {
            var snapshot = _publishedState;
            return snapshot.Conversations.Values.Where(conversation => !conversation.IsDeleted)
                .Select(conversation => Describe(snapshot, conversation));
        }
    }

    public void Attach(ServerContext context)
    {
        lock (_contextGate)
        {
            if (Interlocked.Exchange(ref _context, context) is null)
                LogSyncState("Attached", "Session");
            _transientlyDetachedContext = null;
        }

        _changed();
        Wake();
    }

    public void Detach(ServerContext context, bool transientSessionFailure = false)
    {
        var detached = false;
        lock (_contextGate)
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _context, null, context), context))
            {
                _transientlyDetachedContext = transientSessionFailure ? context : null;
                detached = true;
            }
            else if (!transientSessionFailure && _context is null &&
                     ReferenceEquals(_transientlyDetachedContext, context))
            {
                _transientlyDetachedContext = null;
            }
        }

        if (!detached) return;

        LogSyncState("Detached", "Session");
        _activeFile?.Cancel(DirectFileState.AccessLost);
        _changed();
        Wake();
    }

    public IReadOnlyList<DirectChatMessage> Messages(Guid peerId, string search) =>
        DirectConversationHistory.Project(MessageHistory(peerId), search);

    public DirectMessageHistorySnapshot MessageHistory(Guid peerId)
    {
        var snapshot = _publishedState;
        return DirectConversationHistory.Capture(snapshot.Conversations.GetValueOrDefault(peerId), snapshot.Outbox,
            _profileId);
    }

    public TextNotification? GetNotification(Guid peerId, Guid messageId)
    {
        var snapshot = _publishedState;
        if (GetNotificationSource(snapshot, peerId, messageId, requireUnread: true) is not { } conversation) return null;
        var preview = conversation.SearchIndex![messageId];

        return new TextNotification(new TextContextKey(_instanceId, _profileId), peerId, snapshot.ServerName,
            string.Empty, conversation.DisplayName, preview.Replace('\r', ' ').Replace('\n', ' '), true, messageId);
    }

    public bool CanKeepNotification(Guid peerId, Guid messageId, bool allowRead = false) =>
        GetNotificationSource(_publishedState, peerId, messageId, requireUnread: !allowRead) is not null;

    internal bool CanNotifyInvitation(Guid peerId) =>
        _context?.SessionToken is not null && _publishedState.Conversations.GetValueOrDefault(peerId) is
        { IsDeleted: false, Blocked: false, Muted: false };

    private DirectConversation? GetNotificationSource(DirectInboxState snapshot, Guid peerId, Guid messageId,
        bool requireUnread) =>
        _context?.SessionToken is not null && snapshot.Conversations.GetValueOrDefault(peerId) is
        { IsDeleted: false, Muted: false, Blocked: false, SearchIndex: { } index } conversation &&
        index.ContainsKey(messageId) && (!requireUnread ||
            conversation.Unread > 0 && conversation.ReadMessageIds?.Contains(messageId) != true) &&
        conversation.Operations.Any(operation => operation.MessageId == messageId &&
            operation.AuthorId == peerId && operation.Kind == DirectOperationKind.Message)
            ? conversation
            : null;

    public Task OpenAsync(Guid peerId, string displayName, CancellationToken token) => ExclusiveAsync(async () =>
    {
        if (!_state.Conversations.TryGetValue(peerId, out var conversation))
            await SaveAsync(SetConversation(_state, DirectConversation.New(peerId, displayName)), token)
                .ConfigureAwait(false);
        else if (conversation.IsDeleted ||
                 !string.IsNullOrWhiteSpace(displayName) && conversation.DisplayName != displayName)
            await SaveAsync(SetConversation(_state, conversation with
            {
                DisplayName = string.IsNullOrWhiteSpace(displayName) ? conversation.DisplayName : displayName,
                IsDeleted = false
            }), token).ConfigureAwait(false);
        if (_context is { SessionToken: not null } context)
            await ReadPeerAsync(context, peerId, token).ConfigureAwait(false);
    }, token);

    public Task DeleteConversationsAsync(IReadOnlySet<Guid>? peerIds, CancellationToken token) => ExclusiveAsync(
        async () =>
        {
            var removed = _state.Conversations.Values
                .Where(conversation => (!conversation.IsDeleted || conversation.Operations.Count > 0) &&
                                       (peerIds is null || peerIds.Contains(conversation.PeerId)))
                .Select(conversation => conversation.PeerId).ToHashSet();
            if (removed.Count > 0)
                await DeleteConversationsCoreAsync(removed, token).ConfigureAwait(false);
            await _store.CleanInactiveChangesAsync(_instanceId, _profileId, token).ConfigureAwait(false);
        }, token);

    private async Task DeleteConversationsCoreAsync(HashSet<Guid> removed, CancellationToken token)
    {
        var conversations = new Dictionary<Guid, DirectConversation>(_state.Conversations);
        foreach (var peerId in removed)
        {
            var conversation = conversations[peerId];
            conversations[peerId] = conversation with
            {
                IsDeleted = true,
                Operations = [],
                SearchIndex = null,
                Unread = 0,
                Files = null,
                ReadMessageIds = null,
                ClearedMessageIds = (Guid[])[.. (conversation.ClearedMessageIds ?? []).Union(
                    conversation.Operations.Select(operation => operation.MessageId))
                    .Union((conversation.Files ?? []).Select(item => item.TransferId))
                    .Union(_invitations.Where(pair => pair.Value.MissedCall?.AuthorId == peerId).Select(pair => pair.Key))]
            };
        }

        // Already requested remote message deletions carry no text and can finish independently.
        var next = _state with
        {
            Conversations = conversations,
            PendingCalls = _state.PendingCalls?.Where(call => !removed.Contains(call.AuthorId)).ToArray(),
            Outbox = (DirectOutgoing[])[.. _state.Outbox.Where(item => !removed.Contains(item.PeerId) ||
                                                 item.Operation.Kind == DirectOperationKind.Delete)]
        };
        await SaveAsync(next, token, rewriteCheckpoint: true, afterPublish: () =>
        {
            _scannedOutbox = null;
            _waitingOutbox = [];
            _monitoredOutbox = [];
            foreach (var peerId in removed)
            {
                ForgetFileTransfer(peerId);
                _conversationDeleted(Key(peerId));
            }
        }).ConfigureAwait(false);
    }

    public Task ReadAsync(Guid peerId, CancellationToken token)
    {
        // Delivery publishes each durable batch while holding the gate. Only acknowledge the snapshot seen by the UI.
        var observed = _publishedState.Conversations.GetValueOrDefault(peerId);
        return ExclusiveAsync(async () =>
        {
            if (observed is not { Unread: > 0 } ||
                RequireConversation(peerId) is not { Unread: > 0 } conversation) return;
            var unread = DirectConversationHistory.GetUnreadMessageIds(conversation)!;
            var seen = ReferenceEquals(observed, conversation)
                ? unread
                : DirectConversationHistory.GetUnreadMessageIds(observed)!;
            var newlyRead = unread.Where(seen.Contains).Reverse().ToArray();
            if (newlyRead.Length == 0) return;
            await SaveAsync(MarkRead(_state, conversation, newlyRead), token).ConfigureAwait(false);
            RequestHistorySync();
            Wake();
        }, token);
    }

    private DirectInboxState MarkRead(DirectInboxState state, DirectConversation conversation, Guid[] newlyRead)
    {
        if (newlyRead.Length == 0) return SetConversation(state, conversation);
        var peerId = conversation.PeerId;
        var read = (conversation.ReadMessageIds ?? []).ToHashSet();
        read.UnionWith(newlyRead);
        conversation = conversation with
        {
            Unread = conversation.Unread - newlyRead.Length,
            ReadMessageIds = (Guid[])[.. read]
        };
        var next = SetConversation(state, conversation);
        if (conversation is not { SendReadReceipts: true, Blocked: false, PendingIdentity: null, PeerProfileKey: not null })
            return next;

        // Persist the intent and the local read mark in a single journal entry, even while offline.
        var outbox = next.Outbox.ToList();
        var logicalTime = NextLogicalTime(conversation);
        foreach (var group in newlyRead.Chunk(128))
        {
            var operation = new DirectOperation(Guid.NewGuid(), DirectOperationKind.Read, group[0], _profileId,
                string.Empty, NextOperationUtc(), LogicalTime: logicalTime, ReadIds: group);
            logicalTime = DirectConversationHistory.AdvanceLogicalTime(logicalTime);
            outbox.Add(new DirectOutgoing(peerId, operation,
                new SendDirectMessageRequest(state.InboxId, peerId, Guid.NewGuid(), []),
                DateTimeOffset.UtcNow, ExpectedPeerKey: conversation.PeerProfileKey));
        }
        next = next with { Outbox = (DirectOutgoing[])[.. outbox] };
        return next;
    }

    public Task AllowReadReceiptsAsync(Guid peerId, bool enabled, CancellationToken token) => ExclusiveAsync(() =>
    {
        var next = SetConversation(_state, RequireConversation(peerId) with { SendReadReceipts = enabled });
        return SaveAsync(enabled ? next : CancelPendingReads(next, peerId), token);
    }, token);

    private static DirectInboxState CancelPendingReads(DirectInboxState state, Guid peerId) => state with
    {
        Outbox = (DirectOutgoing[])[.. state.Outbox.Where(item => item.PeerId != peerId ||
            item.Operation.Kind != DirectOperationKind.Read || item.Status != DirectMessageDeliveryStatus.Unknown)]
    };

    public Task MuteAsync(Guid peerId, bool muted, CancellationToken token) => ExclusiveAsync(async () =>
    {
        var current = RequireConversation(peerId);
        var next = current with
        {
            Muted = muted,
            MuteRevision = checked(current.MuteRevision + 1),
            MuteDeviceId = _context?.DeviceId ?? _state.InboxId
        };
        await SaveAsync(SetConversation(_state, next), token).ConfigureAwait(false);
        RequestHistorySync();
    }, token);

    public Task BlockAsync(Guid peerId, bool blocked, CancellationToken token) => ExclusiveAsync(async () =>
    {
        var context = RequireContext();
        await EnsureKeysAsync(context, token).ConfigureAwait(false);
        var peer = await _api.DirectMessageBlockAsync(context, peerId, new SetDirectMessageBlockRequest(_state.InboxId, blocked), token)
            .ConfigureAwait(false);
        await RecordPeerAsync(peer, token).ConfigureAwait(false);
        if (blocked && _activeFile is { } file && file.PeerId == peerId) file.Cancel();
        Wake();
    }, token);

    public Task VerifyAsync(Guid peerId, string comparedEmoji, CancellationToken token) =>
        ExclusiveAsync(() => VerifyFingerprintCoreAsync(peerId, comparedEmoji, compareEmoji: true, token), token);

    public Task VerifyFingerprintAsync(Guid peerId, string comparedFingerprint, CancellationToken token) =>
        ExclusiveAsync(() => VerifyFingerprintCoreAsync(peerId, comparedFingerprint, compareEmoji: false, token), token);

    private async Task VerifyFingerprintCoreAsync(Guid peerId, string comparedValue, bool compareEmoji, CancellationToken token)
    {
        var current = await ReadPeerAsync(RequireContext(), peerId, token).ConfigureAwait(false);
        var conversation = RequireConversation(peerId);
        var peer = current.Devices is [{ ProfilePublicKey: var key }, ..] ? key : null;
        if (peer is null || _state.ProfilePublicKey is null) throw new DirectMessageActionException("Ключ пока недоступен.");
        var fingerprint = DirectDeviceIdentity.Fingerprint(_instanceId, _profileId, _state.ProfilePublicKey, peerId, peer);
        var currentValue = compareEmoji ? DirectMessageFingerprint.ToEmoji(fingerprint) : fingerprint;
        if (!string.Equals(currentValue, comparedValue, StringComparison.Ordinal))
            throw new DirectMessageActionException(compareEmoji
                ? "Ключ изменился. Сверьте новые эмодзи."
                : "Ключ изменился. Сверьте полный отпечаток.");
        var sessions = conversation.PendingIdentity is null
            ? conversation.Sessions
            : new Dictionary<string, DirectPeerSession>();
        var verified = conversation with
        {
            PeerProfileKey = peer,
            PendingIdentity = null,
            VerifiedFingerprint = fingerprint,
            Sessions = sessions
        };
        await SaveAsync(SetConversation(_state, verified), token).ConfigureAwait(false);
        Wake();
    }

    public Task ActivateAsync(CancellationToken token) => ExclusiveAsync(async () =>
    {
        var context = RequireContext();
        if (!_activationRequired && !_state.NeedsActivation) return;
        var current = await _api.DirectMessagePeerAsync(context, _profileId, token).ConfigureAwait(false);
        var generation = current.Devices.SingleOrDefault(device => device.DeviceId == context.DeviceId)?.Generation ?? 0;
        if (!_state.NeedsActivation)
        {
            var keys = _state.AccountState is { } account
                ? DirectMessageCrypto.ResetPreKeys(account).Value
                : DirectMessageCrypto.CreateAccount().Value;
            if (keys is null) throw new DirectMessageActionException("Не удалось подготовить ключи переписки.");
            var conversations = _state.Conversations.ToDictionary(pair => pair.Key,
                pair => pair.Value with
                {
                    Sessions = new Dictionary<string, DirectPeerSession>()
                });
            var outbox = _state.Outbox.Select(item => item.Status is DirectMessageDeliveryStatus.Queued or
                DirectMessageDeliveryStatus.Unknown
                ? item with
                {
                    Status = item.Operation.Kind == DirectOperationKind.Delete
                        ? DirectMessageDeliveryStatus.Expired
                        : DirectMessageDeliveryStatus.Rejected
                }
                : item).ToArray();
            await SaveAsync(WithKeys(_state with
            {
                InboxId = Guid.NewGuid(),
                Generation = generation,
                NeedsActivation = true,
                Conversations = conversations,
                Outbox = outbox,
                Accepted = []
            }, keys), token)
                .ConfigureAwait(false);
        }
        else await SaveAsync(_state with { Generation = generation }, token).ConfigureAwait(false);

        await EnsureKeysAsync(context, token, true).ConfigureAwait(false);
        Wake();
    }, token);

    private async Task RunAsync(CancellationToken token)
    {
        ExceptionDispatchInfo? cleanupFailure = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await MonitorSyncAsync(token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is AppApiException or HttpRequestException or
                                                      IOException or UnauthorizedAccessException or Win32Exception
                                                      or CryptographicException or
                                                      InvalidOperationException or DirectMessageCryptoException
                                                      or DllNotFoundException or
                                                      Microsoft.AspNetCore.SignalR.HubException
                                                      or DirectMessageActionException)
                {
                    var api = exception as AppApiException;
                    var failure = (_syncStage, exception.GetType(), api?.Code, api?.StatusCode);
                    if (_lastSyncFailure != failure)
                        _logger.WriteSafeFailure(exception, $"DirectMessage.Sync.{_syncStage}",
                            instanceId: _instanceId);
                    _lastSyncFailure = failure;
                }

                using var delay = CancellationTokenSource.CreateLinkedTokenSource(token);
                var watcherNeedsRecovery = !_activationRequired && !_publishedState.NeedsActivation &&
                                           _context is
                                           {
                                               State: ServerContextState.Connected, SessionToken: { } credential
                                           } &&
                                           (_lastWatchFailure is not null ||
                                            _hub is { } hub && (!hub.IsConnected || !hub.UsesSessionToken(credential)));
                delay.CancelAfter(WorkerDelay(watcherNeedsRecovery));
                try
                {
                    await _wakeups.Reader.ReadAsync(delay.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, $"DirectMessage.WorkerStopped.{_syncStage}", LogEventLevel.Error,
                instanceId: _instanceId);
            throw;
        }
        finally
        {
            try
            {
                _activeFile?.Cancel();
                await DisposeHubAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                cleanupFailure = ExceptionDispatchInfo.Capture(exception);
                if (exception is not OperationCanceledException || !token.IsCancellationRequested)
                    _logger.WriteSafeFailure(exception, "DirectMessage.WorkerStopped.Cleanup", LogEventLevel.Error,
                        instanceId: _instanceId);
            }
            finally
            {
                if (_syncWatchdog is { } watchdog) await watchdog.DisposeAsync().ConfigureAwait(false);
            }
        }

        cleanupFailure?.Throw();
    }

    private async Task MonitorSyncAsync(CancellationToken token)
    {
        if (_context is not { SessionToken.Length: > 0 } || !_logger.IsEnabled(LogEventLevel.Warning))
        {
            await SynchronizeAsync(token).ConfigureAwait(false);
            return;
        }

        _syncStage = "WaitForInbox";
        var startedAt = Stopwatch.GetTimestamp();
        var completed = false;
        lock (_syncWatchdogGate)
        {
            _slowSyncStage = null;
            _syncMonitorStartedAt = startedAt;
            (_syncWatchdog ??= new Timer(ReportSlowSync, null, Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan)).Change(SlowSyncThreshold, Timeout.InfiniteTimeSpan);
        }

        try
        {
            await SynchronizeAsync(token).ConfigureAwait(false);
            completed = true;
        }
        finally
        {
            lock (_syncWatchdogGate)
            {
                _syncMonitorStartedAt = 0;
                _syncWatchdog.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                if (completed && !token.IsCancellationRequested && _slowSyncStage is { } slowStage)
                    LogSyncState("SlowPassFinished", slowStage);
            }
        }
    }

    private void ReportSlowSync(object? state)
    {
        lock (_syncWatchdogGate)
        {
            if (_syncMonitorStartedAt == 0 || _slowSyncStage is not null || _lifetime.IsCancellationRequested) return;

            var remaining = SlowSyncThreshold - Stopwatch.GetElapsedTime(_syncMonitorStartedAt);
            if (remaining > TimeSpan.Zero)
            {
                _syncWatchdog?.Change(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)),
                    Timeout.InfiniteTimeSpan);
                return;
            }

            _slowSyncStage = _syncStage;
            LogSyncState("Slow", _slowSyncStage, LogEventLevel.Warning);
        }
    }

    private void LogSyncState(string state, string stage, LogEventLevel level = LogEventLevel.Information) =>
        _logger.Write(level, SafeClientLog.DirectMessageSyncTemplate,
            state, stage, _instanceId, _profileId);

    private async Task SynchronizeAsync(CancellationToken token)
    {
        ServerContext? delivery = null;
        await ExclusiveAsync(async () =>
        {
            delivery = await PrepareSyncAsync(token).ConfigureAwait(false);
        }, token).ConfigureAwait(false);
        if (delivery is not null)
        {
            await ReceivePendingAsync(delivery, token).ConfigureAwait(false);
            _syncStage = "FlushOutgoing";
            await FlushOutgoingAsync(delivery, _hub is { IsConnected: true }, token).ConfigureAwait(false);
            await ExclusiveAsync(async () =>
            {
                if (!ReferenceEquals(delivery, _context) || _activationRequired || _state.NeedsActivation) return;
                _syncStage = "DeviceSync";
                await SynchronizeDevicesAsync(delivery, token).ConfigureAwait(false);
            }, token).ConfigureAwait(false);
        }
        if (_lastSyncFailure is { } failure)
        {
            LogSyncState("Recovered", failure.Stage);
            _lastSyncFailure = null;
        }
    }

    private async Task<ServerContext?> PrepareSyncAsync(CancellationToken token)
    {
        if (_context is not { SessionToken: { } accessToken } context)
        {
            _syncStage = "DisconnectWatcher";
            await DisposeHubAsync().ConfigureAwait(false);
            return null;
        }

        var previous = _hub;
        var reconnecting = previous is not { IsConnected: true } || !previous.UsesSessionToken(accessToken);
        if (reconnecting && _api is IAppApi discovery)
        {
            _syncStage = "VerifyServerInstance";
            var server = await discovery.GetServerInfoAsync(context.ServerAddress, token).ConfigureAwait(false);
            if (server.InstanceId != context.InstanceId || !ReferenceEquals(_context, context))
                throw new AppApiException(AppApiError.RequestFailed, "InvalidInstance");
        }

        _syncStage = "EnsureKeys";
        await EnsureKeysAsync(context, token).ConfigureAwait(false);
        if (reconnecting)
        {
            _syncStage = "WatchInbox";
            var hub = new SignalRDirectMessageClient(context);
            var subscribed = false;
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
                attempt.CancelAfter(TimeSpan.FromSeconds(5));
                hub.Changed += Wake;
                hub.BlockChanged += OnBlockChanged;
                hub.Signal += OnSignal;
                hub.InvitationChanged += OnInvitationChanged;
                hub.DeviceSync += OnDeviceSync;
                var watch = await hub.StartAsync(_state.InboxId, attempt.Token).ConfigureAwait(false);
                if (watch.InboxId != _state.InboxId || watch.Generation != _state.Generation)
                    throw new AppApiException(AppApiError.InvalidResponse);
                subscribed = ReferenceEquals(_context, context) && context.SessionToken == accessToken;
            }
            catch (Exception exception) when (exception is AppApiException or
                                                  HttpRequestException or OperationCanceledException
                                                  or Microsoft.AspNetCore.SignalR.HubException or
                                                  System.Net.WebSockets.WebSocketException or IOException
                                                  or InvalidOperationException or
                                                  AggregateException)
            {
                // SignalR can wrap shutdown cancellation in a transport failure aggregate.
                token.ThrowIfCancellationRequested();
                var api = exception as AppApiException;
                var watchFailure = (exception.GetType(), api?.Code, api?.StatusCode);
                if (_lastWatchFailure != watchFailure)
                    _logger.WriteSafeFailure(exception, "DirectMessage.WatchInbox", instanceId: _instanceId);
                _lastWatchFailure = watchFailure;
            }
            finally
            {
                if (!subscribed)
                {
                    _syncStage = "RetireWatcher";
                    await RetireHubAsync(hub).ConfigureAwait(false);
                    _syncStage = "WatchInbox";
                }
            }

            if (subscribed)
            {
                if (_lastWatchFailure is not null)
                    LogSyncState("Reconnected", "WatchInbox");
                else if (previous is null)
                    LogSyncState("Connected", "WatchInbox");
                else if (!previous.IsConnected)
                    LogSyncState("Reconnected", "WatchInbox");
                _lastWatchFailure = null;
                ResetHistory();
                _hub = hub;
                foreach (var dialog in _state.Conversations.Values.Where(dialog => !dialog.IsDeleted))
                    _blockRefresh.TryAdd(dialog.PeerId, 0);
                RequestHistorySync();
                if (previous is not null)
                {
                    _syncStage = "RetireWatcher";
                    await RetireHubAsync(previous).ConfigureAwait(false);
                }
            }
        }

        _syncStage = "ReceiveSignals";
        await ReceiveInvitationChangesAsync(reconnecting, token).ConfigureAwait(false);
        await ReceiveSignalsAsync(context, token).ConfigureAwait(false);
        if (Interlocked.Exchange(ref _deliveryRequested, 0) != 0 || reconnecting ||
            Environment.TickCount64 >= _nextDelivery)
        {
            _nextDelivery = Environment.TickCount64 + 20_000;
            await RefreshBlocksAsync(context, token).ConfigureAwait(false);
            return context;
        }

        _syncStage = "DeviceSync";
        await SynchronizeDevicesAsync(context, token).ConfigureAwait(false);
        return null;
    }

    private async Task EnsureKeysAsync(ServerContext context, CancellationToken token, bool approveActivation = false)
    {
        if ((_state.NeedsActivation || _activationRequired) && !approveActivation)
            throw new DirectMessageActionException("Активируйте личные сообщения на этом устройстве.");
        if (_state.AccountState is null)
        {
            var keys = DirectMessageCrypto.CreateAccount().Value ??
                       throw new DirectMessageActionException("Не удалось подготовить ключи переписки.");
            await SaveAsync(WithKeys(_state, keys), token).ConfigureAwait(false);
        }

        if (_state.Generation > 0 && !approveActivation && _state.PendingPreKeys.Count == 0) return;
        try
        {
            var proof = DirectDeviceIdentity.Sign(context, _state.InboxId, _state.Identity!);
            var result = await _api.DirectMessagePublishKeysAsync(context,
                new PublishDirectMessageKeysRequest(_state.InboxId, _state.Generation, _state.Identity!, _state.FallbackKey!, _state.PendingPreKeys,
                    _state.Generation == 0 || approveActivation, proof.PublicKey, proof.Signature), token).ConfigureAwait(false);
            if (result.InboxId != _state.InboxId || result.Generation < Math.Max(1, _state.Generation))
                throw new DirectMessageActionException("Сервер вернул некорректную версию личного профиля.");
            _activationRequired = false;
            await SaveAsync(
                _state with { Generation = result.Generation, NeedsActivation = false, PendingPreKeys = [], ProfilePublicKey = proof.PublicKey },
                token).ConfigureAwait(false);
        }
        catch (AppApiException exception) when (exception.StatusCode == 409)
        {
            _activationRequired = true;
            _changed();
            throw new DirectMessageActionException("Ключи этого устройства изменились. Подтвердите повторную активацию.");
        }
    }

    private static DirectInboxState WithKeys(DirectInboxState state, DirectMessageAccountBundle keys) => state with
    {
        AccountState = keys.AccountState,
        Identity = keys.Identity,
        FallbackKey = keys.FallbackKey,
        PendingPreKeys = keys.OneTimeKeys
    };

    private async Task<DirectMessagePeerDto> ReadPeerAsync(ServerContext context, Guid peerId, CancellationToken token)
    {
        var peer = await _api.DirectMessagePeerAsync(context, peerId, token).ConfigureAwait(false);
        if (peer.UserId != peerId) throw new AppApiException(AppApiError.InvalidResponse);
        await RecordPeerAsync(peer, token).ConfigureAwait(false);
        return peer;
    }

    private async Task<DirectMessagePeerDto> ReadOwnDevicesAsync(ServerContext context, CancellationToken token)
    {
        var own = await _api.DirectMessagePeerAsync(context, _profileId, token).ConfigureAwait(false);
        if (own.UserId != _profileId || !DirectDeviceIdentity.ValidDirectory(_instanceId, own) ||
            !own.Devices.Any(item => item.DeviceId == context.DeviceId && item.InboxId == _state.InboxId &&
                item.Identity == _state.Identity && item.Generation == _state.Generation &&
                item.ProfilePublicKey == _state.ProfilePublicKey))
            throw new DirectMessageActionException("Не удалось проверить ключи ваших устройств.");
        _directories[_profileId] = own;
        return own;
    }

    private async Task RecordPeerAsync(DirectMessagePeerDto peer, CancellationToken token)
    {
        if (peer.UserId == _profileId || peer.UserId == Guid.Empty || !DirectDeviceIdentity.ValidDirectory(_instanceId, peer))
            throw new DirectMessageActionException("Не удалось проверить подпись ключей собеседника.");
        _directories[peer.UserId] = peer;
        var conversation = _state.Conversations.GetValueOrDefault(peer.UserId) ??
                           DirectConversation.New(peer.UserId, peer.DisplayName);
        var next = conversation with { DisplayName = peer.DisplayName, Blocked = peer.IsBlocked };
        if (peer.Devices is [{ ProfilePublicKey: { } identity }, ..])
            next = next.PeerProfileKey is null
                ? next with { PeerProfileKey = identity }
                : identity != next.PeerProfileKey || next.PendingIdentity is not null
                    ? next with { PendingIdentity = identity }
                    : next;
        if (next != conversation || !_state.Conversations.ContainsKey(peer.UserId))
        {
            var state = SetConversation(_state, next);
            if (next.Blocked || next.PendingIdentity is not null) state = CancelPendingReads(state, peer.UserId);
            await SaveAsync(state, token).ConfigureAwait(false);
        }
    }

    private DirectConversationOverview Describe(DirectInboxState state, DirectConversation conversation)
    {
        var peer = conversation.PendingIdentity ?? conversation.PeerProfileKey;
        var fingerprint = state.ProfilePublicKey is { } own && peer is not null
            ? DirectDeviceIdentity.Fingerprint(_instanceId, _profileId, own, conversation.PeerId, peer)
            : null;
        return new DirectConversationOverview(Key(conversation.PeerId), conversation.DisplayName, state.ServerName, conversation.Muted,
            conversation.Blocked, conversation.PendingIdentity is not null,
            fingerprint is not null && fingerprint == conversation.VerifiedFingerprint &&
            conversation.PendingIdentity is null,
            fingerprint is null ? null : DirectMessageFingerprint.ToEmoji(fingerprint), conversation.Unread,
            _context?.SessionToken is not null, _activationRequired || state.NeedsActivation)
        {
            FullFingerprint = fingerprint,
            SendReadReceipts = conversation.SendReadReceipts
        };
    }

    private DirectConversationKey Key(Guid peerId) => new(_instanceId, _profileId, peerId);

    private ServerContext RequireContext() => _context is { SessionToken: not null } context
        ? context
        : throw new DirectMessageActionException("Сервер переписки сейчас недоступен.");

    private DirectConversation RequireConversation(Guid peerId) => _state.Conversations.GetValueOrDefault(peerId) ??
                                                                   throw new DirectMessageActionException(
                                                                       "Диалог недоступен.");

    private static DirectInboxState SetConversation(DirectInboxState state, DirectConversation conversation)
    {
        var values = new Dictionary<Guid, DirectConversation>(state.Conversations)
        { [conversation.PeerId] = conversation };
        return state with { Conversations = values };
    }

    private async Task SaveAsync(DirectInboxState next, CancellationToken token, bool rewriteCheckpoint = false,
        Action? afterPublish = null)
    {
        if (_storageError is not null)
            throw new DirectMessageActionException(
                "Локальное хранилище личных сообщений повреждено и доступно только для чтения.");
        if (_context is { } context) next = next with { ServerName = context.ServerName };
        if (_batchOriginal is not null)
        {
            _state = next;
            _batchDirty = true;
            return;
        }

        await _store.SaveAsync(new DirectInboxFile(1, _instanceId, _profileId, next), _state, token, rewriteCheckpoint)
            .ConfigureAwait(false);
        _state = next;
        _publishedState = next;
        afterPublish?.Invoke();
        _changed();
    }

    private async Task CommitBatchAsync(CancellationToken token)
    {
        var original = _batchOriginal ?? throw new InvalidOperationException("No inbox batch is active.");
        var next = _state;
        var dirty = _batchDirty;
        var arrivals = _batchArrivals.ToArray();
        _batchOriginal = null;
        _batchDirty = false;
        _batchArrivals.Clear();
        try
        {
            if (dirty)
            {
                if (_storageError is not null)
                    throw new DirectMessageActionException(
                        "Локальное хранилище личных сообщений повреждено и доступно только для чтения.");
                await _store.SaveAsync(new DirectInboxFile(1, _instanceId, _profileId, next), original, token).ConfigureAwait(false);
            }

            _state = next;
            _publishedState = next;
        }
        catch
        {
            _state = original;
            throw;
        }

        try
        {
            if (dirty) _changed();
            foreach (var arrival in arrivals) _received(arrival);
        }
        catch
        {
            /* Durable inbox state must not be rolled back for observer failures. */
        }
    }

    private async Task ExclusiveAsync(Func<Task> action, CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void OnBlockChanged(Guid peerId)
    {
        if (_publishedState.Conversations.ContainsKey(peerId)) _blockRefresh.TryAdd(peerId, 0);
    }

    private async Task RefreshBlocksAsync(ServerContext context, CancellationToken token)
    {
        // A refresh may race another change. Remove before the GET, leaving any later invalidation pending.
        foreach (var peerId in _blockRefresh.Keys.Take(4))
        {
            if (HasReadySignal() || !_invitationChanges.IsEmpty) break;
            if (!_blockRefresh.TryRemove(peerId, out _) ||
                _state.Conversations.GetValueOrDefault(peerId) is not { IsDeleted: false }) continue;
            try { await ReadPeerAsync(context, peerId, token).ConfigureAwait(false); }
            catch (AppApiException error) when (error.StatusCode is 403 or 404) { }
            catch (Exception error) when (error is AppApiException or HttpRequestException or
                DirectMessageActionException)
            {
                _blockRefresh.TryAdd(peerId, 0);
            }
        }
    }

    private void Wake()
    {
        Interlocked.Exchange(ref _deliveryRequested, 1);
        _wakeups.Writer.TryWrite(true);
    }

    private async Task DisposeHubAsync()
    {
        ResetHistory();
        if (_hub is not { } hub) return;
        _hub = null;
        await RetireHubAsync(hub).ConfigureAwait(false);
    }

    private async Task RetireHubAsync(SignalRDirectMessageClient hub)
    {
        hub.Changed -= Wake;
        hub.BlockChanged -= OnBlockChanged;
        hub.Signal -= OnSignal;
        hub.InvitationChanged -= OnInvitationChanged;
        hub.DeviceSync -= OnDeviceSync;
        await hub.DisposeAsync().ConfigureAwait(false);
    }
}
