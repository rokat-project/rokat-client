using System.Diagnostics;
using Rokat.Client.Core.Audio;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Diagnostics;
using Rokat.Media.Diagnostics;
using Rokat.Client.Core.Transport;
using Rokat.Contracts;

namespace Rokat.Client.Core.Text;

/// <summary>Coordinates one server text context, including bootstrap, replay, gaps and process-local state.</summary>
public sealed partial class TextChannelCoordinator : IAsyncDisposable
{
    private const int RecentModerationNoticeLimit = 128;
    private readonly ITextChannelApi _api;
    private readonly ITextRealtimeClient _realtime;
    private readonly Uri _serverAddress;
    private readonly TimeProvider _timeProvider;
    private string _accessToken;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _replayGate = new(1, 1);
    private readonly SemaphoreSlim _connectionGate = new(1, 1);
    private readonly TextEventApplier _events;
    private readonly TextDraftStore _drafts = new();
    private readonly TextOutgoingQueue _outgoing = new();
    private readonly SemaphoreSlim _sendSlots = new(4, 4);
    private readonly Lock _outgoingGate = new();
    private readonly Dictionary<Guid, SendQueue> _channelSends = [];
    private Task _sendBackoff = Task.CompletedTask;
    private int _realtimeSendBusy;
    private long _uncertainSendGeneration = -1;
    private readonly TextTypingStore _typing = new();
    private readonly TextUnreadTracker _unread;
    private readonly TextNotificationPolicy _notifications;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, ChannelSummary> _channels = new();
    private readonly Dictionary<Guid, SortedDictionary<long, BufferedLiveEvent>> _liveBuffer = new();
    private readonly Lock _liveBufferGate = new();
    private readonly Lock _scopeGate = new();
    private readonly Dictionary<Guid, long> _metadataSequences = new();
    private readonly HashSet<Guid> _recoveringScopes = [];
    private readonly HashSet<Task> _gapRecoveryTasks = [];
    private readonly SemaphoreSlim _drainGate = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _invalidatedScopes = new();
    private int _reconnectStarted;
    private bool _reconnectPending;
    private bool _protocolRejected;
    private bool _transportConnected;
    private int _refreshRequested;
    private long _connectionGeneration;
    private long _bootstrapRevision;
    private readonly ChannelPresenceSession _presence;
    private volatile string? _sessionRevocationReason;
    private volatile bool _bootstrapping;
    private volatile bool _disposed;
    private Guid? _visibleChannel;
    private readonly Lock _viewGate = new();
    private readonly Lock _moderationNoticeGate = new();
    private readonly HashSet<Guid> _moderationNotices = [];
    private readonly Queue<Guid> _moderationNoticeOrder = new();
    private Task? _presenceLoop;
    private Task? _metadataRefresh;
    private bool _metadataRefreshRunning;

    public TextChannelCoordinator(TextContextKey context, Guid userId, Uri serverAddress, string accessToken,
        ITextChannelApi api, ITextRealtimeClient realtime, TimeProvider? timeProvider = null,
        string? readStatePath = null,
        TextHistoryCacheOptions? historyCacheOptions = null,
        IProfileFileAccess? profileFileAccess = null)
    {
        Context = context;
        UserId = userId;
        _serverAddress = serverAddress;
        _accessToken = accessToken;
        _api = api;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _realtime = realtime;
        _presence = new ChannelPresenceSession(realtime, _timeProvider, ThrowIfSessionRevoked);
        _historyCacheOptions = historyCacheOptions ?? new TextHistoryCacheOptions();
        if (_historyCacheOptions.MessagesPerChannel < 1 || _historyCacheOptions.TotalMessages < 1)
            throw new ArgumentOutOfRangeException(nameof(historyCacheOptions));
        _events = new TextEventApplier(userId);
        _events.EventApplied += OnChatFeatureEventApplied;
        _events.MessageStored += OnMessageStored;
        _unread = new TextUnreadTracker(userId, readStatePath, profileFileAccess);
        _notifications = new TextNotificationPolicy(userId);
        _realtime.EventReceived += OnEventReceivedAsync;
        _realtime.TypingReceived += OnTypingReceivedAsync;
        _realtime.VoicePresenceChanged += OnVoicePresenceChangedAsync;
        _realtime.ProfileChanged += OnProfileChangedAsync;
        _realtime.MemberPresenceChanged += OnMemberPresenceChangedAsync;
        _realtime.QuickNotificationReceived += OnQuickNotificationReceivedAsync;
        _realtime.MemberModerationNoticeReceived += OnMemberModerationNoticeReceivedAsync;
        _realtime.GameActivityChanged += OnGameActivityChangedAsync;
        _realtime.ServerInfoChanged += OnServerInfoChangedAsync;
        _realtime.ChannelParticipantChanged += OnChannelParticipantChangedAsync;
        _realtime.MediaQualityChanged += OnMediaQualityChangedAsync;
        _realtime.AfkSettingsChanged += OnAfkSettingsChangedAsync;
        _realtime.ProfileSettingsChanged += OnProfileSettingsChangedAsync;
        InitializeAutoModeration();
        _realtime.ConnectionStateChanged += OnConnectionStateChanged;
        _realtime.SessionRevoked += OnSessionRevoked;
    }

    public TextContextKey Context { get; }
    public Guid UserId { get; }

    public DateTimeOffset ServerUtcNow => (_api as IServerClock)?.GetServerUtcNow(_serverAddress)
                                          ?? _timeProvider.GetUtcNow();

    public TextConnectionState State
    {
        get;
        private set
        {
            if (field == value) return;
            field = value;
            RefreshOwnTimeout();
        }
    } = TextConnectionState.Disconnected;
    public ChannelPermission ServerPermissions { get; private set; }
    public ChannelPermission? EveryoneServerPermissions { get; private set; }
    public Guid? StartTextChannelId { get; private set; }
    public ServerAppearanceDto? ServerAppearance { get; private set; }
    public BootstrapResponse? Snapshot { get; private set; }

    /// <summary>Identifies applied permissions independently of local updates to media settings.</summary>
    public long BootstrapRevision => Volatile.Read(ref _bootstrapRevision);
    public bool IsNotificationDevice =>
        TextNotificationPolicy.ShouldRouteToThisDevice(_notifications.DeviceMode, _notifications.IsActiveDevice);

    public IReadOnlyCollection<ChannelSummary> Channels
    {
        get
        {
            lock (_scopeGate) return (ChannelSummary[])[.. _channels.Values];
        }
    }

    public event Action<TextChannelCoordinator>? StateChanged;
    public event Action<TextChannelCoordinator, string>? SessionRevoked;
    public event Action<TextChannelCoordinator>? SnapshotChanged;
    public event Action<TextChannelCoordinator, VoicePresenceChanged>? VoicePresenceChanged;
    public event Action<TextChannelCoordinator, ProfileChanged>? ProfileChanged;
    public event Action<TextChannelCoordinator, MemberPresenceChanged>? MemberPresenceChanged;
    public event Action<TextChannelCoordinator, QuickNotificationReceived>? QuickNotificationReceived;
    public event Action<TextChannelCoordinator, MemberModerationNotice>? MemberModerationNoticeReceived;
    public event Action<TextChannelCoordinator, Guid>? ChannelChanged;
    public event Action<TextChannelCoordinator, Guid>? OutgoingChanged;
    public event Action<TextChannelCoordinator, MessageDto>? NotificationRequested;
    public event Action<TextChannelCoordinator, TextNotificationRequest>? DeliveryNotificationRequested;
    public event Action<TextChannelCoordinator, Exception>? OperationFailed;
    public event Action<TextChannelCoordinator, Guid, Exception>? PresenceFailed;
    public event Action<TextChannelCoordinator, Guid>? PresenceRecovered;
    public event Action<ServerInfoResponse>? ServerInfoChanged;
    public event Action<ChannelParticipantChanged>? ChannelParticipantChanged;

    private Task OnChannelParticipantChangedAsync(ChannelParticipantChanged notice)
    {
        if (!_disposed && IsChannelReadable(notice.ChannelId)) ChannelParticipantChanged?.Invoke(notice);
        return Task.CompletedTask;
    }

    private Task OnQuickNotificationReceivedAsync(QuickNotificationReceived notice)
    {
        if (_disposed || State != TextConnectionState.Connected || notice is null ||
            notice.SenderUserId == Guid.Empty || notice.SenderUserId == UserId ||
            string.IsNullOrWhiteSpace(notice.SenderDisplayName)) return Task.CompletedTask;

        var isVoiceInvite = notice.VoiceChannelId is { } channelId && channelId != Guid.Empty &&
                            !string.IsNullOrWhiteSpace(notice.VoiceChannelName) && notice.Message is null;
        var isMessage = notice.VoiceChannelId is null && notice.VoiceChannelName is null &&
                        !string.IsNullOrWhiteSpace(notice.Message) &&
                        notice.Message.Length <= QuickNotificationLimits.MaximumMessageLength;
        if (isVoiceInvite || isMessage) QuickNotificationReceived?.Invoke(this, notice);
        return Task.CompletedTask;
    }

    private Task OnMemberModerationNoticeReceivedAsync(MemberModerationNotice notice)
    {
        if (_disposed || notice.Id == Guid.Empty || notice.Actions is not { Count: > 0 })
            return Task.CompletedTask;

        lock (_moderationNoticeGate)
        {
            if (!_moderationNotices.Add(notice.Id)) return Task.CompletedTask;
            _moderationNoticeOrder.Enqueue(notice.Id);
            if (_moderationNoticeOrder.Count > RecentModerationNoticeLimit)
                _moderationNotices.Remove(_moderationNoticeOrder.Dequeue());
        }

        if (!_disposed) MemberModerationNoticeReceived?.Invoke(this, notice);
        return Task.CompletedTask;
    }

    public Task SendQuickNotificationAsync(QuickNotificationRequest request,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ThrowIfSessionRevoked();
        if (State != TextConnectionState.Connected || !_transportConnected)
            throw new AppApiException(AppApiError.Unreachable);
        return _realtime.SendQuickNotificationAsync(request, cancellationToken);
    }

    private Task OnMediaQualityChangedAsync(ServerMediaQualityDto policy)
    {
        if (_disposed || State != TextConnectionState.Connected) return Task.CompletedTask;
        lock (_scopeGate)
        {
            foreach (var channel in _channels.Values.Where(x => x is { Type: ChannelType.Voice, Settings: not null }))
            {
                var effective = MediaQualityPolicy.EffectiveMicrophoneBitrate(channel.MicrophoneBitrateKbps,
                    policy.MaximumMicrophoneBitrateKbps);
                _channels[channel.Id] = channel with
                {
                    Settings = channel.Settings! with
                    {
                        EffectiveMicrophoneBitrateKbps = effective,
                        MicrophoneLimitedByServer = effective != channel.MicrophoneBitrateKbps
                    }
                };
            }

            if (Snapshot is { } snapshot) Snapshot = snapshot with { Channels = (ChannelSummary[])[.. _channels.Values] };
        }

        SnapshotChanged?.Invoke(this);
        return Task.CompletedTask;
    }

    private Task OnServerInfoChangedAsync(ServerInfoResponse info)
    {
        if (!_disposed && info.InstanceId == Context.InstanceId) ServerInfoChanged?.Invoke(info);
        return Task.CompletedTask;
    }

    public event Action<TextChannelCoordinator, Guid>? ScopeRevoked;
    /// <summary>Сбрасывает позицию просмотра при откате истории без отзыва доступа к каналу.</summary>
    public event Action<Guid>? ReadPositionReset;
    public event Action<TextChannelCoordinator, Guid>? NotificationBannersDisabled;

    public void SetVisibleChannel(Guid? channelId)
    {
        lock (_viewGate)
        {
            _visibleChannel = channelId;
        }
    }

    private bool IsVisibleChannel(Guid channelId)
    {
        lock (_viewGate)
        {
            return _visibleChannel == channelId;
        }
    }

    public Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        return BootstrapAndReplayAsync(cancellationToken);
    }

    /// <summary>Restarts the realtime text transport when the user explicitly requests recovery.</summary>
    public Task ReconnectAsync(CancellationToken cancellationToken = default)
    {
        return StartConnectionAsync(true, cancellationToken);
    }

    /// <summary>Replaces an ambiguous or newly issued profile session and rebuilds realtime subscriptions from bootstrap.</summary>
    public Task ReconnectAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        return StartConnectionAsync(true, cancellationToken, accessToken: accessToken);
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        return StartConnectionAsync(false, cancellationToken);
    }

    /// <summary>Starts chat and keeps its same-session reconnect loop alive after a temporary startup failure.</summary>
    public async Task StartWithReconnectAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && CanRetryConnection(exception))
        {
            OnConnectionStateChanged(false);
        }
    }

    /// <summary>Определяет, можно ли повторить подключение к чату без нового входа.</summary>
    public static bool CanRetryConnection(Exception exception) => exception switch
    {
        AppApiException api => !ConnectionCoordinator.RequiresExplicitSignIn(api.ServerCode) &&
                               !IsPermanentProtocolFailure(api) &&
                               (api.Code is AppApiError.Unreachable or AppApiError.Timeout ||
                                api.IsRateLimited || api.StatusCode is >= 500),
        HttpRequestException or TimeoutException => true,
        _ => false
    };

    private async Task StartConnectionAsync(bool reconnecting, CancellationToken cancellationToken,
        bool failureIsTerminal = true, string? accessToken = null, long? automaticAttempt = null)
    {
        ThrowIfDisposed();
        await _events.InitializeHistoryCacheAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _connectionGate.WaitAsync(linked.Token).ConfigureAwait(false);
        long generation = 0;
        var started = Stopwatch.GetTimestamp();
        var stage = "ConnectTransport";
        try
        {
            ThrowIfDisposed();
            lock (_scopeGate)
            {
                // A user initiated reconnect may complete while the automatic loop is waiting on
                // this gate. Do not tear down that healthy connection for a stale retry.
                if (automaticAttempt.HasValue && (_protocolRejected || _transportConnected && !_reconnectPending)) return;
                _protocolRejected = false;
                if (accessToken is not null)
                {
                    _accessToken = accessToken;
                    _sessionRevocationReason = null;
                }

                ThrowIfSessionRevoked();
                ResetChatFeatureScopes();
                RetirePendingPresence();
                generation = ++_connectionGeneration;
                CaptureModerationBaseline();
                State = reconnecting ? TextConnectionState.Reconnecting : TextConnectionState.Connecting;
            }

            StateChanged?.Invoke(this);
            if (reconnecting)
                ClientOperationalDiagnostics.RecordConnection(ClientDiagnosticOperation.RealtimeRecovery, stage,
                    "Started", attempt: automaticAttempt);
            if (reconnecting && _api is IAppApi discovery)
            {
                stage = "VerifyServerInstance";
                var server = await discovery.GetServerInfoAsync(_serverAddress, linked.Token).ConfigureAwait(false);
                if (server.InstanceId != Context.InstanceId)
                    throw new AppApiException(AppApiError.RequestFailed, "InvalidInstance");
            }

            stage = "ConnectTransport";
            await _realtime.ConnectAsync(_serverAddress, _accessToken, linked.Token).ConfigureAwait(false);
            stage = "ConfirmConnection";
            lock (_scopeGate)
            {
                if (generation != _connectionGeneration) throw new AppApiException(AppApiError.Unreachable);
                if (reconnecting)
                {
                    // Unapplied events belong to the old transport. Recover from committed cursors
                    // against the new subscription, which may follow a database restore.
                    ResetLiveBuffer();
                    _metadataSequences.Clear();
                }

                _transportConnected = true;
            }

            lock (_gameVersions)
            {
                _gameVersions.Clear();
            }

            stage = "BootstrapAndReplay";
            await BootstrapAndReplayCoreAsync(linked.Token, generation).ConfigureAwait(false);
            _presenceLoop ??= Task.WhenAll(KeepPresenceAsync(), KeepProfileSettingsAsync());
            await RetryPendingProfileSettingsAsync(linked.Token).ConfigureAwait(false);
            lock (_scopeGate)
            {
                if (generation == _connectionGeneration && _transportConnected) _reconnectPending = false;
            }

            // A different destination may have been selected while offline without changing our own mode.
            if (reconnecting && generation == Volatile.Read(ref _connectionGeneration))
                NotificationDevicesChanged?.Invoke();

            RequestGameActivityPublish();
            if (reconnecting)
                ClientOperationalDiagnostics.RecordConnection(ClientDiagnosticOperation.RealtimeRecovery, stage,
                    "Ready", attempt: automaticAttempt,
                    durationMilliseconds: Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception exception)
        {
            _bootstrapping = false;
            var rejection = exception as AppApiException;
            if (rejection is { StatusCode: 401 or 403, ServerCode: null } && !linked.IsCancellationRequested)
            {
                // A failed hub upgrade does not reliably carry the API error body.
                try
                {
                    await _api.GetBootstrapAsync(_serverAddress, _accessToken, linked.Token).ConfigureAwait(false);
                }
                catch (AppApiException probe)
                {
                    if (ConnectionCoordinator.RequiresExplicitSignIn(probe.ServerCode))
                        rejection = probe;
                }
            }

            if (rejection is { ServerCode: { } code } && ConnectionCoordinator.RequiresExplicitSignIn(code))
                OnSessionRevoked(code);
            if (reconnecting && !_lifetime.IsCancellationRequested)
            {
                var apiFailure = exception as AppApiException;
                var reason = linked.IsCancellationRequested ? "Cancelled" :
                    ClientOperationalDiagnostics.ConnectionFailureReason(exception);
                ClientOperationalDiagnostics.RecordConnection(ClientDiagnosticOperation.RealtimeRecovery, stage,
                    reason, apiFailure?.StatusCode, apiFailure?.RequestId, automaticAttempt,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }

            if (!_lifetime.IsCancellationRequested)
            {
                bool stopRecovery;
                lock (_scopeGate)
                {
                    // Finish only the failing attempt. A later disconnect still owns its pending retry.
                    stopRecovery = generation == _connectionGeneration &&
                                   _sessionRevocationReason is null && rejection is not null &&
                                   IsPermanentProtocolFailure(rejection);
                    if (stopRecovery)
                    {
                        _protocolRejected = true;
                        _transportConnected = false;
                        _reconnectPending = false;
                    }

                    State = stopRecovery || (failureIsTerminal && generation == _connectionGeneration) ||
                            _sessionRevocationReason is not null
                        ? TextConnectionState.Failed
                        : TextConnectionState.Reconnecting;
                }

                StateChanged?.Invoke(this);
                if (stopRecovery && automaticAttempt.HasValue)
                {
                    OperationFailed?.Invoke(this, exception);
                    return;
                }
            }

            if (rejection is not null && !ReferenceEquals(rejection, exception)) throw rejection;
            throw;
        }
        finally
        {
            _connectionGate.Release();
        }

        await FlushOutgoingAsync(linked.Token).ConfigureAwait(false);
    }

    public string? GetDraft(Guid channelId)
    {
        return _drafts.Get(Context, channelId);
    }

    public void SetDraft(Guid channelId, string? value)
    {
        _drafts.Set(Context, channelId, value);
    }

    /// <summary>Returns the channel's pending sends in enqueue order.</summary>
    public IReadOnlyList<TextOutgoingItem> GetOutgoing(Guid channelId)
    {
        return _outgoing.Get(Context, channelId);
    }

    public void RetryOutgoing(Guid channelId, Guid clientMessageId)
    {
        if (!IsChannelReadable(channelId)) return;
        if (_outgoing.Retry(Context, channelId, clientMessageId)) OutgoingChanged?.Invoke(this, channelId);
    }

    public void DiscardOutgoing(Guid channelId, Guid clientMessageId)
    {
        if (_outgoing.Discard(Context, channelId, clientMessageId)) OutgoingChanged?.Invoke(this, channelId);
    }

    public TextOutgoingItem QueueMessage(Guid channelId, string? content, Guid? clientMessageId = null,
        Guid? replyToMessageId = null, IReadOnlyList<Guid>? attachmentIds = null, ReplyPreviewDto? replyPreview = null)
    {
        ThrowIfDisposed();
        var item = _outgoing.Enqueue(Context, channelId, content, clientMessageId, replyToMessageId, attachmentIds,
            replyPreview);
        OutgoingChanged?.Invoke(this, channelId);
        return item;
    }

    public IReadOnlyList<MessageDto> GetMessages(Guid channelId)
    {
        return ProjectMessages(channelId);
    }

    public long GetReadSequence(Guid channelId)
    {
        return _unread.GetReadSequence(channelId);
    }

    public long GetAppliedSequence(Guid channelId)
    {
        return _events.GetAppliedSequence(channelId);
    }

    public IReadOnlyList<TextTypingIndicator> GetTyping(Guid channelId, DateTimeOffset now)
    {
        lock (_scopeGate)
        {
            return IsReadableChannel(channelId) ? _typing.Get(channelId, now) : [];
        }
    }

    public long GetUnread(Guid channelId)
    {
        lock (_scopeGate)
        {
            // Unopened forum topics track unread activity without a subscribed channel summary.
            if (!_channels.TryGetValue(channelId, out var channel))
                return _unread.GetForumParent(channelId) is { } forumId && IsReadableChannel(forumId)
                    ? _unread.GetUnread(channelId)
                    : 0;
            if (!IsReadableChannel(channelId)) return 0;
            return channel.Type == ChannelType.Forum
                ? _unread.GetForumUnread(channelId)
                : _unread.GetUnread(channelId);
        }
    }

    /// <summary>Returns a known unread sequence for a readable text channel.</summary>
    public long? GetFirstUnreadSequence(Guid channelId)
    {
        lock (_scopeGate)
        {
            return _channels.GetValueOrDefault(channelId)?.Type == ChannelType.Text && IsReadableChannel(channelId)
                ? _unread.GetFirstUnreadSequence(channelId)
                : null;
        }
    }

    /// <summary>Counts unread messages that qualify for the channel's configured notification mode.</summary>
    public long GetNotificationUnreadCount(Guid channelId)
    {
        lock (_scopeGate)
        {
            if (!IsReadableChannel(channelId) || _notifications.DoNotDisturb ||
                _notifications.IsMuted(Context, channelId)) return 0;

            var notificationMode = _notifications.Resolve(Context, channelId);
            var isForum = _channels.TryGetValue(channelId, out var channel) && channel.Type == ChannelType.Forum;
            if (isForum)
            {
                return _unread.GetForumTopicUnread(channelId).Sum(topic =>
                {
                    if (_notifications.IsMuted(Context, topic.ScopeId)) return 0;
                    // Closed topics can have persisted unread counts before their first live event restores routing.
                    return notificationMode switch
                    {
                        TextNotificationMode.AllMessages => topic.Unread,
                        TextNotificationMode.MentionsOnly => topic.Mentions,
                        _ => 0
                    };
                });
            }
            return notificationMode switch
            {
                TextNotificationMode.AllMessages => _unread.GetUnread(channelId),
                TextNotificationMode.MentionsOnly => _unread.GetMentionUnread(channelId),
                _ => 0
            };
        }
    }

    public bool IsChannelReadable(Guid channelId)
    {
        lock (_scopeGate)
        {
            return IsReadableChannel(channelId);
        }
    }

    /// <summary>Returns the last confirmed permissions for a scope that has not been invalidated.</summary>
    public ChannelPermission GetChannelPermissions(Guid channelId)
    {
        lock (_scopeGate)
        {
            return _sessionRevocationReason is null && !_invalidatedScopes.ContainsKey(channelId) &&
                   _channels.TryGetValue(channelId, out var channel)
                ? channel.Permissions
                : ChannelPermission.None;
        }
    }

    /// <summary>Returns the cached permissions for a profile with only the Everyone role.</summary>
    public ChannelPermission? GetEveryoneChannelPermissions(Guid channelId)
    {
        lock (_scopeGate)
        {
            var channel = _channels.GetValueOrDefault(channelId);
            if (channel is not { Type: ChannelType.ForumPost, CategoryId: { } forumId })
                return channel?.EveryonePermissions;
            var inherited = _channels.GetValueOrDefault(forumId)?.EveryonePermissions;
            return inherited is { } permissions && !permissions.HasFlag(ChannelPermission.ReadForumHistory)
                ? permissions & ~ChannelPermission.ViewChannel
                : inherited;
        }
    }

    public void SetNotificationSettings(Guid? channelId, TextNotificationMode mode)
    {
        ChangeNotificationSettings(channelId, () => _notifications.Set(Context, channelId, mode));
    }

    public void ClearNotificationSettings(Guid channelId)
    {
        ChangeNotificationSettings(channelId, () => _notifications.Clear(Context, channelId));
    }

    public void SetDoNotDisturb(bool enabled)
    {
        lock (_scopeGate)
        {
            if (_notifications.DoNotDisturb == enabled) return;
            _notifications.DoNotDisturb = enabled;
            if (!enabled) return;
            foreach (var channel in GetNotificationScopes(null))
                NotificationBannersDisabled?.Invoke(this, channel);
        }
    }

    private void ChangeNotificationSettings(Guid? channelId, Action update)
    {
        // Serialize policy changes with notification admission. Cancellation handlers
        // capture/invalidate platform tickets synchronously before a new live event
        // can be accepted under the new preference.
        lock (_scopeGate)
        {
            var previousModes = GetNotificationScopes(channelId)
                .Select(channel => (Channel: channel, Mode: _notifications.Resolve(Context, channel)))
                .ToArray();
            update();
            foreach (var (channel, mode) in previousModes)
            {
                var next = _notifications.Resolve(Context, channel);
                if (mode != next && (next == TextNotificationMode.Nothing || mode == TextNotificationMode.AllMessages))
                    NotificationBannersDisabled?.Invoke(this, channel);
            }
        }
    }

    private IEnumerable<Guid> GetNotificationScopes(Guid? channelId)
    {
        var channels = channelId is { } channel
            ? [channel]
            : _channels.Values.Where(HasChat).Select(item => item.Id);
        return channels.Concat(_notifications.GetTopicScopes(Context, channelId)).Distinct();
    }

    public async Task FlushOutgoingAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        while (State == TextConnectionState.Connected && _outgoing.QueuedChannels(Context) is { Length: > 0 } channels)
            await Task.WhenAll(channels.Select(channel => DrainChannelAsync(channel, linked.Token))).ConfigureAwait(false);
    }

    /// <summary>Serializes publications for one channel while any callers are active or waiting.</summary>
    private sealed class SendQueue
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public int Users;
    }

    private async Task InChannelOrderAsync(Guid channel, Func<Task> send, CancellationToken token)
    {
        SendQueue queue;
        lock (_outgoingGate)
        {
            if (!_channelSends.TryGetValue(channel, out queue!)) _channelSends.Add(channel, queue = new());
            queue.Users++;
        }

        try
        {
            await queue.Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await _sendSlots.WaitAsync(token).ConfigureAwait(false);
                try { await send().ConfigureAwait(false); }
                finally { _sendSlots.Release(); }
            }
            finally { queue.Gate.Release(); }
        }
        finally
        {
            lock (_outgoingGate)
                if (--queue.Users == 0) _channelSends.Remove(channel);
        }
    }

    private async Task DrainChannelAsync(Guid channelId, CancellationToken token)
    {
        while (State == TextConnectionState.Connected && _outgoing.GetNextQueued(Context, channelId) is { } item)
            await InChannelOrderAsync(channelId, () => SendQueuedAsync(item, token), token).ConfigureAwait(false);
    }

    /// <summary>Publishes uploaded attachments in the same order as plain messages in the channel.</summary>
    public Task PublishPreparedMessageAsync(SendMessageRequest request,
        CancellationToken cancellationToken = default) =>
        InChannelOrderAsync(request.ChannelId, () => PublishPreparedCoreAsync(request, cancellationToken),
            cancellationToken);

    private async Task PublishPreparedCoreAsync(SendMessageRequest request, CancellationToken cancellationToken)
    {
        await WaitForSendBudgetAsync(cancellationToken).ConfigureAwait(false);
        ThrowIfDisposed();
        if (State != TextConnectionState.Connected || !IsChannelReadable(request.ChannelId))
            throw new InvalidOperationException("The message channel is unavailable.");
        // An independent event can confirm the command and leave the history window
        // before the transport reports failure. Keep its receipt only for this attempt.
        var delivered = false;
        void Observe(MessageDto message)
        {
            if (MatchesCommand(message, request.ChannelId, request.ClientMessageId))
                Volatile.Write(ref delivered, true);
        }

        _events.MessageStored += Observe;
        try
        {
            var result = await SendOnAvailableTransportAsync(request, cancellationToken).ConfigureAwait(false);
            var accepted = RequireAcceptedMessage(result, request.ChannelId, request.ClientMessageId);
            lock (_scopeGate)
            {
                if (IsReadableChannel(request.ChannelId)) StoreAcceptedMessage(accepted);
            }
        }
        catch (Exception error)
        {
            if (error is AppApiException api && IsSharedBackoff(api))
                DeferSending(ApiRetryDelay.WithJitter(TimeSpan.FromMilliseconds(150), api.RetryAfter));
            lock (_scopeGate)
            {
                if (Volatile.Read(ref delivered) || _events.GetMessages(request.ChannelId).Any(message =>
                        MatchesCommand(message, request.ChannelId, request.ClientMessageId)))
                    return;
            }

            throw;
        }
        finally
        {
            _events.MessageStored -= Observe;
        }

        PublishHistoryChanged(request.ChannelId);
    }

    /// <summary>Передаёт курсору только строки, которые всё ещё принадлежат текущей истории.</summary>
    public void ReportVisibleMessage(TextVisibleReadCursor cursor, MessageDto message)
    {
        lock (_scopeGate)
        {
            if (IsVisibleChannel(message.ChannelId) && IsReadableChannel(message.ChannelId) &&
                _events.GetMaterializedMessage(message.ChannelId, message.MessageId)?.Sequence == message.Sequence)
                cursor.ReportVisibleSequence(message.Sequence);
        }
    }

    public Task MarkReadAsync(Guid channelId, long sequence, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_scopeGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsVisibleChannel(channelId) || !IsReadableChannel(channelId)) return Task.CompletedTask;
            var previous = _unread.GetReadSequence(channelId);
            _unread.MarkRead(channelId, sequence);
            if (!_transportConnected || sequence <= previous) return Task.CompletedTask;
            _pendingReadPositions.AddOrUpdate(channelId, sequence, (_, pending) => Math.Max(pending, sequence));
        }
        return FlushPendingReadPositionAsync(channelId, cancellationToken);
    }

    public Task<MessageDto> EditMessageAsync(Guid channelId, Guid messageId, long expectedVersion, string content,
        CancellationToken cancellationToken = default) =>
        EditMessageAsync(channelId, messageId, expectedVersion, content, null, cancellationToken);

    /// <summary>Edits a committed message and updates the local snapshot immediately after confirmation.</summary>
    public Task<MessageDto> EditMessageAsync(Guid channelId, Guid messageId, long expectedVersion, string content,
        IReadOnlyList<Guid>? removedAttachmentIds, CancellationToken cancellationToken = default)
    {
        return ChangeMessageContentAsync(channelId, messageId, content, deleted: false,
            () => _realtime.EditMessageAsync(
                new EditMessageRequest(Guid.NewGuid(), channelId, messageId, expectedVersion, content,
                    removedAttachmentIds), cancellationToken));
    }

    /// <summary>Deletes a committed message and applies its tombstone to the local snapshot.</summary>
    public Task<MessageDto> DeleteMessageAsync(Guid channelId, Guid messageId, long expectedVersion,
        CancellationToken cancellationToken = default, bool moderator = false)
    {
        return ChangeMessageContentAsync(channelId, messageId, content: null, deleted: true,
            () => _realtime.DeleteMessageAsync(
                new DeleteMessageRequest(Guid.NewGuid(), channelId, messageId, expectedVersion, moderator),
                cancellationToken));
    }

    private async Task<MessageDto> ChangeMessageContentAsync(Guid channelId, Guid messageId, string? content,
        bool deleted, Func<Task<MessageDto>> execute)
    {
        var change = BeginContentChange(channelId, messageId, content, deleted);
        try
        {
            var message = await execute().ConfigureAwait(false);
            lock (_scopeGate)
            {
                if (!IsReadableChannel(channelId) ||
                    !ReferenceEquals(_contentChanges.GetValueOrDefault(messageId), change))
                    throw new InvalidOperationException("The edited message is no longer available.");
                ApplyContentChange(message);
            }

            PublishHistoryChanged(channelId);
            return message;
        }
        finally
        {
            EndContentChange(channelId, messageId, change);
        }
    }

    private void ApplyContentChange(MessageDto message)
    {
        if (!MergeConfirmedMutation(message)) return;
        MessageContentChanged?.Invoke(this, message);
    }

    private bool MergeConfirmedMutation(MessageDto message)
    {
        if (!_events.ReplaceMessage(message)) return false;
        _snapshotScopes.GetValueOrDefault(message.ChannelId)?.MutationsDuringReset?.Add(message.MessageId);
        return true;
    }

    /// <summary>Adds one durable reaction and applies the authoritative aggregate to the local snapshot.</summary>
    public Task<ReactionMutationResult> AddReactionAsync(Guid channelId, Guid messageId, string emoji,
        long? expectedMessageVersion = null, CancellationToken cancellationToken = default)
    {
        return ChangeReactionAsync(channelId, messageId, emoji, expectedMessageVersion, add: true, cancellationToken);
    }

    /// <summary>Removes one durable reaction and applies the authoritative aggregate to the local snapshot.</summary>
    public Task<ReactionMutationResult> RemoveReactionAsync(Guid channelId, Guid messageId, string emoji,
        long? expectedMessageVersion = null, CancellationToken cancellationToken = default)
    {
        return ChangeReactionAsync(channelId, messageId, emoji, expectedMessageVersion, add: false, cancellationToken);
    }

    private async Task<ReactionMutationResult> ChangeReactionAsync(Guid channelId, Guid messageId, string emoji,
        long? expectedMessageVersion, bool add, CancellationToken cancellationToken, PendingReactionChanges? owner = null)
    {
        var request = new ReactionRequest(Guid.NewGuid(), emoji, expectedMessageVersion);
        var key = (channelId, request.RequestId);
        lock (_scopeGate)
        {
            ThrowIfDisposed();
            if (!IsReadableChannel(channelId) ||
                owner is not null && !ReferenceEquals(_reactionChanges.GetValueOrDefault(messageId), owner))
                throw new InvalidOperationException("The message is no longer available.");
            _pendingReactionRequests.Add(key);
        }

        try
        {
            var result = await (add
                ? _realtime.AddReactionAsync(channelId, messageId, request, cancellationToken)
                : _realtime.RemoveReactionAsync(channelId, messageId, request, cancellationToken)).ConfigureAwait(false);
            lock (_scopeGate)
            {
                if (!IsReadableChannel(channelId) || !_pendingReactionRequests.Contains(key))
                    throw new InvalidOperationException("The message is no longer available.");
                if (result.MessageId == messageId)
                {
                    _events.ReplaceReactionSnapshot(channelId, result.MessageId, result.Reactions, result.ScopeSequence);
                    _snapshotScopes.GetValueOrDefault(channelId)?.MutationsDuringReset?.Add(messageId);
                }
            }

            PublishHistoryChanged(channelId);
            return result;
        }
        finally
        {
            lock (_scopeGate) _pendingReactionRequests.Remove(key);
        }
    }

    /// <summary>Sends transient typing presence for an active channel.</summary>
    public Task SendTypingAsync(Guid channelId, bool isTyping, CancellationToken cancellationToken = default)
    {
        return _realtime.SendTypingAsync(new TypingRequest(Guid.NewGuid(), channelId, isTyping), cancellationToken);
    }

    private void OnMessageStored(MessageDto message) => _outgoing.Reconcile(Context, UserId, message);

    private static bool IsSharedBackoff(Exception error) =>
        error is AppApiException { IsRateLimited: true } or AppApiException { RetryAfter: not null };

    private void DeferSending(TimeSpan delay)
    {
        lock (_outgoingGate)
        {
            var wait = Task.Delay(delay, _timeProvider, _lifetime.Token);
            Volatile.Write(ref _sendBackoff, _sendBackoff.IsCompleted ? wait : Task.WhenAll(_sendBackoff, wait));
        }
    }

    private async Task WaitForSendBudgetAsync(CancellationToken token)
    {
        while (Volatile.Read(ref _sendBackoff) is { IsCompleted: false } wait)
            await wait.WaitAsync(token).ConfigureAwait(false);
    }

    private async Task<SendMessageResult> SendOnAvailableTransportAsync(SendMessageRequest request,
        CancellationToken token)
    {
        // AppHub processes one invocation per connection. An independent channel can use the
        // same idempotent command over HTTP while the first invocation is still outstanding.
        if (_api is not ITextMessageApi http)
            return await _realtime.SendMessageAsync(request, token).ConfigureAwait(false);
        if (Interlocked.CompareExchange(ref _realtimeSendBusy, 1, 0) != 0)
            return await http.SendMessageAsync(_serverAddress, _accessToken, request, token).ConfigureAwait(false);
        var generation = Volatile.Read(ref _connectionGeneration);
        try
        {
            if (_uncertainSendGeneration == generation)
                return await http.SendMessageAsync(_serverAddress, _accessToken, request, token).ConfigureAwait(false);
            return await _realtime.SendMessageAsync(request, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException or HttpRequestException
            or AppApiException { Code: AppApiError.Timeout or AppApiError.Unreachable })
        {
            // A client timeout does not release the server's invocation slot. Reuse it only after reconnect.
            _uncertainSendGeneration = generation;
            throw;
        }
        finally
        {
            Volatile.Write(ref _realtimeSendBusy, 0);
        }
    }

    private async Task SendQueuedAsync(TextOutgoingItem item, CancellationToken cancellationToken)
    {
        if (item.State == TextOutgoingState.Sending) return;
        if (State != TextConnectionState.Connected) return;
        if (!_outgoing.MarkSending(item.ClientMessageId)) return;
        OutgoingChanged?.Invoke(this, item.ChannelId);
        var request = new SendMessageRequest(item.RequestId, item.ChannelId, item.ClientMessageId, item.Content,
            item.ReplyToMessageId, item.AttachmentIds);
        try
        {
            SendMessageResult result;
            for (var attempt = 0; ; attempt++)
                try
                {
                    await WaitForSendBudgetAsync(cancellationToken).ConfigureAwait(false);
                    if (!_outgoing.IsSending(item)) return;
                    if (State != TextConnectionState.Connected)
                        throw new AppApiException(AppApiError.Unreachable);
                    if (!IsChannelReadable(item.ChannelId))
                        throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.Forbidden);
                    result = await SendOnAvailableTransportAsync(request, cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (Exception exception) when (IsTransientSendFailure(exception))
                {
                    var delay = ApiRetryDelay.WithJitter(TimeSpan.FromMilliseconds(150 * (attempt + 1)),
                        (exception as AppApiException)?.RetryAfter);
                    if (IsSharedBackoff(exception)) DeferSending(delay);
                    else if (attempt < 2)
                        await Task.Delay(delay, _timeProvider, cancellationToken).ConfigureAwait(false);
                    if (attempt >= 2 || State != TextConnectionState.Connected) throw;
                }

            var accepted = RequireAcceptedMessage(result, item.ChannelId, item.ClientMessageId);
            lock (_scopeGate)
            {
                if (IsReadableChannel(item.ChannelId))
                {
                    StoreAcceptedMessage(accepted);
                    PublishHistoryChanged(item.ChannelId);
                }

                _outgoing.MarkConfirmed(item.ClientMessageId);
            }

            OutgoingChanged?.Invoke(this, item.ChannelId);
        }
        catch (Exception exception)
        {
            lock (_scopeGate)
            {
                if (_events.GetMessages(item.ChannelId).Any(message =>
                        MatchesCommand(message, item.ChannelId, item.ClientMessageId)))
                {
                    _outgoing.MarkConfirmed(item.ClientMessageId);
                    OutgoingChanged?.Invoke(this, item.ChannelId);
                    return;
                }
            }

            var failure = exception as AppApiException;
            _outgoing.MarkFailed(item.ClientMessageId, failure?.ServerCode, failure?.PublicExplanation,
                failure?.RestrictedUntil);
            OutgoingChanged?.Invoke(this, item.ChannelId);
            if (cancellationToken.IsCancellationRequested) throw;
            ChannelChanged?.Invoke(this, item.ChannelId);
        }
    }

    private bool MatchesCommand(MessageDto message, Guid channelId, Guid clientMessageId) =>
        message.AuthorId == UserId && message.ChannelId == channelId && message.ClientMessageId == clientMessageId &&
        message.MessageId != Guid.Empty && message.Sequence > 0 && message.Version > 0;

    private MessageDto RequireAcceptedMessage(SendMessageResult? result, Guid channelId, Guid clientMessageId) =>
        result?.Message is { } message && MatchesCommand(message, channelId, clientMessageId)
            ? message
            : throw new AppApiException(AppApiError.InvalidResponse);

    private void StoreAcceptedMessage(MessageDto accepted)
    {
        if (!_events.TryStoreConfirmation(accepted))
            throw new AppApiException(AppApiError.InvalidResponse);
        if (_snapshotScopes.TryGetValue(accepted.ChannelId, out var loading))
            (loading.ConfirmedDuringLoad ??= []).Add(accepted.MessageId);
    }

    private static bool IsTransientSendFailure(Exception exception)
    {
        return exception switch
        {
            AppApiException { Code: AppApiError.Unreachable or AppApiError.Timeout } => true,
            AppApiException { Code: AppApiError.RequestFailed, IsRateLimited: true } => true,
            AppApiException { Code: AppApiError.RequestFailed, ServerCode: null or ApiErrorCodes.InternalError }
                => true,
            TimeoutException or HttpRequestException => true,
            _ => false
        };
    }

    private async Task BootstrapAndReplayAsync(CancellationToken cancellationToken, bool onlyRequested = false,
        long? expectedGeneration = null)
    {
        ThrowIfDisposed();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _connectionGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            if (expectedGeneration.HasValue && expectedGeneration != Volatile.Read(ref _connectionGeneration)) return;
            if (onlyRequested && State == TextConnectionState.Connected &&
                Volatile.Read(ref _refreshRequested) == 0) return;
            await BootstrapAndReplayCoreAsync(linked.Token, expectedGeneration,
                verifySubscriptions: expectedGeneration.HasValue && !onlyRequested).ConfigureAwait(false);
        }
        finally
        {
            _connectionGate.Release();
        }

        await FlushOutgoingAsync(linked.Token).ConfigureAwait(false);
    }

    private async Task<BootstrapResponse> ReadBootstrapAsync(CancellationToken cancellationToken)
    {
        var snapshot = await _api.GetBootstrapAsync(_serverAddress, _accessToken, cancellationToken)
            .ConfigureAwait(false);
        if (snapshot.InstanceId != Context.InstanceId || snapshot.UserId != UserId)
            throw new AppApiException(AppApiError.InvalidResponse);
        return snapshot;
    }

    private async Task BootstrapAndReplayCoreAsync(CancellationToken cancellationToken, long? expectedGeneration,
        bool verifySubscriptions = true)
    {
        ThrowIfSessionRevoked();
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            long generation;
            lock (_scopeGate)
            {
                generation = expectedGeneration ?? _connectionGeneration;
            }

            do
            {
                lock (_scopeGate)
                {
                    ThrowIfSessionRevoked();
                    ThrowIfConnectionChanged(generation);
                    Interlocked.Exchange(ref _refreshRequested, 0);
                    _bootstrapping = true;
                    if (State != TextConnectionState.Connected)
                    {
                        State = TextConnectionState.Bootstrapping;
                        StateChanged?.Invoke(this);
                    }
                }

                var bootstrap = await ReadBootstrapAsync(cancellationToken).ConfigureAwait(false);
                if (Volatile.Read(ref _refreshRequested) != 0) continue;
                var subscribed = await ApplyBootstrapAsync(bootstrap, generation, verifySubscriptions, cancellationToken)
                    .ConfigureAwait(false);
                if (subscribed) verifySubscriptions = false;
                if (Volatile.Read(ref _refreshRequested) != 0) continue;
                _bootstrapping = false;
                await DrainLiveBufferAsync(cancellationToken).ConfigureAwait(false);
            } while (Interlocked.Exchange(ref _refreshRequested, 0) != 0);

            bool stateChanged;
            lock (_scopeGate)
            {
                ThrowIfSessionRevoked();
                ThrowIfConnectionChanged(generation);
                stateChanged = State != TextConnectionState.Connected;
                State = TextConnectionState.Connected;
                RefreshCachedChatFeatures();
            }

            if (stateChanged) StateChanged?.Invoke(this);
        }
        finally
        {
            _bootstrapping = false;
        }
    }

    /// <summary>Returns whether subscriptions were registered before a pending metadata refresh.</summary>
    private async Task<bool> ApplyBootstrapAsync(BootstrapResponse bootstrap, long generation, bool verifySubscriptions,
        CancellationToken cancellationToken)
    {
        bootstrap = await RestoreForumScopeAsync(bootstrap, cancellationToken).ConfigureAwait(false);
        var currentReadable = bootstrap.Channels.Where(item => HasChat(item) && item.CanRead)
            .Select(item => item.Id).ToHashSet();
        Guid[] revokedScopes;
        lock (_scopeGate)
        {
            ThrowIfConnectionChanged(generation);
            if (Volatile.Read(ref _refreshRequested) != 0) return false;
            ServerPermissions = bootstrap.ServerPermissions;
            EveryoneServerPermissions = bootstrap.EveryoneServerPermissions;
            StartTextChannelId = bootstrap.StartTextChannelId;
            ServerAppearance = bootstrap.ServerAppearance;
            Snapshot = bootstrap;
            Interlocked.Increment(ref _bootstrapRevision);
            revokedScopes = [.. _channels.Values.Where(item => HasChat(item) && item.CanRead &&
                                                           !currentReadable.Contains(item.Id))
                .Select(item => item.Id)];
            var availableIds = bootstrap.Channels.Select(item => item.Id).ToHashSet();
            foreach (var removed in _channels.Values.Where(item => item.IsTemporary && !availableIds.Contains(item.Id)))
                ForgetDeletedScope(removed.Id);

            _channels.Clear();
            foreach (var channel in bootstrap.Channels) _channels[channel.Id] = channel;
            _invalidatedScopes.Clear();
            foreach (var watermark in bootstrap.ScopeWatermarks)
                _metadataSequences[watermark.Key] =
                    Math.Max(_metadataSequences.GetValueOrDefault(watermark.Key), watermark.Value);
            foreach (var revoked in revokedScopes) InvalidateScope(revoked);
        }

        ApplyAutoModSettings(bootstrap.AutoModSettings);
        // Publish confirmed permissions before subscription/replay I/O. Credential
        // rotation is not a connection-state change, but revoked access is immediate.
        SnapshotChanged?.Invoke(this);
        foreach (var revoked in revokedScopes)
            await _realtime.UnsubscribeChannelAsync(new UnsubscribeChannelRequest(Guid.NewGuid(), revoked),
                    cancellationToken)
                .ConfigureAwait(false);

        var subscriptions = new List<SubscribeChannelRequest>();
        foreach (var channel in bootstrap.Channels.Where(item => HasChat(item) && item.CanRead))
        {
            lock (_scopeGate)
            {
                if (Volatile.Read(ref _refreshRequested) != 0) return false;
                if (!IsReadableChannel(channel.Id)) continue;
                var unreadCursor = _unread.GetEventSequence(channel.Id);
                var previousCursor = Math.Max(_events.GetAppliedSequence(channel.Id), unreadCursor);
                long localSequence;
                if (channel.Type == ChannelType.ForumPost)
                {
                    localSequence = Math.Max(_unread.EnsureInitialized(channel.Id),
                        _events.GetAppliedSequence(channel.Id));
                    _unread.Advance(channel.Id, localSequence);
                    if (channel.CategoryId is { } forumId)
                    {
                        _unread.SetForumParent(channel.Id, forumId);
                        _notifications.SetParentScope(Context, channel.Id, forumId);
                    }
                }
                else
                {
                    // A bootstrap can trail already applied events. Only the subscription
                    // acknowledgement below can confirm a rollback and reset read progress.
                    localSequence = _unread.Initialize(channel.Id,
                        Math.Max(unreadCursor, bootstrap.ScopeWatermarks.GetValueOrDefault(channel.Id)));
                }

                if (!_history.ContainsKey(channel.Id))
                    _events.ReplaceHistory(channel.Id, [], localSequence);

                subscriptions.Add(new SubscribeChannelRequest(Guid.NewGuid(), channel.Id,
                    Math.Max(previousCursor, _events.GetAppliedSequence(channel.Id))));
            }
        }

        var rolledBack = new HashSet<Guid>();
        Dictionary<Guid, long> boundaries;
        if (subscriptions.Count == 0) boundaries = [];
        else
        {
            boundaries = await _presence.SubscribeAsync(subscriptions, cancellationToken).ConfigureAwait(false);

            foreach (var request in subscriptions)
            {
                var boundary = boundaries[request.ChannelId];
                if (boundary >= request.AfterSequence) continue;
                var snapshotBoundary = bootstrap.ScopeWatermarks.GetValueOrDefault(request.ChannelId);
                if (boundary < snapshotBoundary)
                {
                    // The database changed again after this bootstrap snapshot was read.
                    Interlocked.Exchange(ref _refreshRequested, 1);
                    return true;
                }

                bool reloadHistory;
                await _replayGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    lock (_scopeGate)
                    {
                        ThrowIfConnectionChanged(generation);
                        if (!IsReadableChannel(request.ChannelId)) continue;
                        reloadHistory = _history.ContainsKey(request.ChannelId);
                        // Replay changes committed between bootstrap and the subscription acknowledgement.
                        ResetRolledBackScope(request.ChannelId, snapshotBoundary);
                        rolledBack.Add(request.ChannelId);
                    }
                }
                finally
                {
                    _replayGate.Release();
                }

                if (reloadHistory)
                    await LoadHistoryPageAsync(request.ChannelId, true, cancellationToken, replayGeneration: generation)
                        .ConfigureAwait(false);
                else
                    ChannelChanged?.Invoke(this, request.ChannelId);
            }
        }

        if (rolledBack.Count != 0) ReconcileRestoredModeration(generation, bootstrap.AutoModSettings);

        // A server can read the acknowledgement cursor just before registering the subscription.
        // Check apparently current channels once per transport without replaying every channel.
        if (Volatile.Read(ref _refreshRequested) != 0) return subscriptions.Count > 0;
        if (verifySubscriptions && subscriptions.Any(request => request.AfterSequence == boundaries[request.ChannelId]))
        {
            var confirmed = await ReadBootstrapAsync(cancellationToken).ConfigureAwait(false);
            var readable = confirmed.Channels.Where(item => HasChat(item) && item.CanRead)
                .Select(item => item.Id).ToHashSet();
            foreach (var channel in bootstrap.Channels)
            {
                if (channel.Type == ChannelType.ForumPost || !boundaries.TryGetValue(channel.Id, out var acknowledged))
                    continue;
                var latest = confirmed.ScopeWatermarks.GetValueOrDefault(channel.Id);
                if (!readable.Contains(channel.Id) || latest < acknowledged)
                {
                    // Reconcile revoked access or a second database rollback before applying any events.
                    Interlocked.Exchange(ref _refreshRequested, 1);
                    return true;
                }
                boundaries[channel.Id] = latest;
            }
        }

        foreach (var channel in bootstrap.Channels.Where(item => HasChat(item) && item.CanRead))
        {
            if (!boundaries.TryGetValue(channel.Id, out var boundary)) continue;
            if (rolledBack.Contains(channel.Id) || channel.Type == ChannelType.ForumPost ||
                RequiresLiveRecovery(channel.Id) ||
                _unread.GetEventSequence(channel.Id) < _events.GetAppliedSequence(channel.Id) ||
                _events.GetAppliedSequence(channel.Id) < Math.Max(bootstrap.ScopeWatermarks.GetValueOrDefault(channel.Id), boundary))
                await ReplayChannelAsync(channel.Id, cancellationToken, boundary).ConfigureAwait(false);
        }

        return subscriptions.Count > 0;
    }

    private async Task ReplayChannelAsync(Guid channelId, CancellationToken cancellationToken, long requiredThrough = 0,
        long? expectedGeneration = null, bool drainPending = false)
    {
        await _replayGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var historyChanged = false;
        long generation;
        lock (_scopeGate) generation = _connectionGeneration;
        try
        {
            if (expectedGeneration.HasValue && expectedGeneration != generation) return;
            var expectedThrough = Math.Max(BeginLiveRecovery(channelId), requiredThrough);
            var applied = _events.GetAppliedSequence(channelId);
            var after = Math.Min(applied, _unread.GetEventSequence(channelId));
            if (drainPending)
            {
                // A queued replay can follow a database rollback which removed the old gap.
                // Observe both the window and the unread boundary only after taking the replay gate.
                var missingThrough = after < applied ? applied : BufferedGapBoundary(channelId);
                expectedThrough = Math.Max(expectedThrough, missingThrough);
                if (after >= expectedThrough) return;
            }

            var archiveRebuilt = false;
            while (true)
            {
                var previousAfter = after;
                EventReplayResponse response;
                try
                {
                    response = await _api.GetEventsAsync(_serverAddress, _accessToken, channelId, after,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (!ApplyReplayPage(channelId, generation, response, ref after, ref historyChanged)) return;
                }
                catch (Exception exception) when (exception is AppApiException
                {
                    ServerCode: ApiErrorCodes.SnapshotRequired
                }
                                                  || (!archiveRebuilt && exception is InvalidDataException))
                {
                    var archiveDamaged = exception is InvalidDataException;
                    var recovered = await RestoreReplaySnapshotAsync(channelId, after, generation, cancellationToken,
                            preserveUnread: archiveDamaged)
                        .ConfigureAwait(false);
                    if (!recovered.HasValue) return;
                    archiveRebuilt |= archiveDamaged;
                    if (recovered < after)
                    {
                        // Read replay again after discarding the obsolete per-scope buffer.
                        after = recovered.Value;
                        expectedThrough = 0;
                        continue;
                    }

                    // The snapshot repairs message bodies. Replay still applies unread effects from the original cursor.
                    if (archiveDamaged) continue;
                    RequireRecoveredBoundary(channelId, expectedThrough);
                    return;
                }

                if (!response.HasMore) break;
                if (response.NextAfter is not { } nextAfter || nextAfter <= previousAfter || nextAfter < after) break;
                after = nextAfter;
            }

            RequireRecoveredBoundary(channelId, expectedThrough);
        }
        finally
        {
            CompleteLiveRecovery(channelId);
            _replayGate.Release();
            if (historyChanged && generation == Volatile.Read(ref _connectionGeneration) && IsChannelReadable(channelId))
                ChannelChanged?.Invoke(this, channelId);
        }
    }

    private bool ApplyReplayPage(Guid channelId, long generation, EventReplayResponse response, ref long after,
        ref bool historyChanged)
    {
        lock (_scopeGate)
        {
            if (generation != _connectionGeneration || !IsReadableChannel(channelId)) return false;
            var previousSequence = _events.GetAppliedSequence(channelId);
            try
            {
                foreach (var @event in response.Events)
                {
                    if (@event.Type is ChannelEventType.ChannelChanged or ChannelEventType.PermissionChanged &&
                        @event.ScopeSequence > _metadataSequences.GetValueOrDefault(@event.ScopeId))
                    {
                        RequestMetadataRefresh(@event);
                        // History reads and lease repairs may be the only source of a rights change.
                        if (!_bootstrapping) StartMetadataRefresh();
                        return false;
                    }

                    var applied = _events.TryApply(@event);
                    if (applied) ApplyChannelView(@event);

                    // History may already contain this message version while its
                    // unread create/delete effect still needs replaying.
                    if (applied || @event.ScopeSequence > _unread.GetEventSequence(channelId))
                    {
                        if (@event.Type == ChannelEventType.ForumChanged) ApplyForumActivity(@event, false);
                        else if (@event.Message is { } replayMessage)
                            _unread.Apply(replayMessage, @event.ScopeSequence,
                                @event.Type == ChannelEventType.MessageCreated);
                        _unread.Advance(channelId, @event.ScopeSequence);
                    }

                    after = Math.Max(after, @event.ScopeSequence);
                }

                return true;
            }
            finally
            {
                // A metadata refresh or a failed event can interrupt a page after earlier events committed.
                // Update the loaded window before cache maintenance can discard the newly replayed messages.
                if (_events.GetAppliedSequence(channelId) > previousSequence)
                {
                    CommitHistoryChanges(channelId);
                    historyChanged = true;
                }
            }
        }
    }

    private async Task<long?> RestoreReplaySnapshotAsync(Guid channelId, long rejectedCursor, long generation,
        CancellationToken cancellationToken, bool preserveUnread = false)
    {
        bool isForum;
        lock (_scopeGate)
        {
            if (generation != _connectionGeneration || !IsReadableChannel(channelId)) return null;
            isForum = _channels[channelId].Type == ChannelType.Forum;
        }

        long? forumBoundary = null;
        if (isForum)
        {
            // A forum parent has its own cursor but no message-history route.
            var bootstrap = await ReadBootstrapAsync(cancellationToken).ConfigureAwait(false);
            if (bootstrap.ScopeWatermarks.TryGetValue(channelId, out var boundary)) forumBoundary = boundary;
        }
        else if (!await LoadHistoryPageAsync(channelId, true, cancellationToken, rejectedEventCursor: rejectedCursor,
                     replayGeneration: generation, preserveUnread: preserveUnread).ConfigureAwait(false))
        {
            // A concurrent cache clear can retire the history request before its snapshot is applied.
            lock (_scopeGate)
            {
                if (generation != _connectionGeneration || !IsReadableChannel(channelId)) return null;

                Interlocked.Exchange(ref _refreshRequested, 1);
                StartMetadataRefresh();
            }

            return null;
        }

        lock (_scopeGate)
        {
            if (generation != _connectionGeneration || !IsReadableChannel(channelId)) return null;
            if (isForum)
            {
                if (forumBoundary is not { } boundary)
                {
                    Interlocked.Exchange(ref _refreshRequested, 1);
                    InvalidateScope(channelId);
                    return null;
                }

                if (boundary < rejectedCursor) ResetRolledBackScope(channelId, boundary);
                else
                {
                    _events.ReplaceHistory(channelId, [], boundary);
                    if (!preserveUnread)
                    {
                        if (boundary > rejectedCursor) _forumSnapshotTails[channelId] = boundary;
                        foreach (var notice in BufferedSnapshotEvents(channelId, boundary))
                        {
                            if (notice.ScopeSequence == boundary) _forumSnapshotTails.Remove(channelId);
                            if (notice.Type == ChannelEventType.ForumChanged) ApplyForumActivity(notice, false);
                        }
                    }
                }
                ForumChanged?.Invoke(this, channelId, null);
            }

            // Retention expiry does not imply rollback. Only ResetRolledBackScope may discard
            // confirmed progress. Keep the previous unread boundary if the snapshot fails.
            var recovered = _events.GetAppliedSequence(channelId);
            if (!preserveUnread) _unread.Advance(channelId, recovered);
            return recovered;
        }
    }

    private Task OnVoicePresenceChangedAsync(VoicePresenceChanged notice)
    {
        lock (_scopeGate)
        {
            if (_lifetime.IsCancellationRequested || State != TextConnectionState.Connected ||
                !_channels.TryGetValue(notice.ChannelId, out var channel) || channel.Type != ChannelType.Voice ||
                channel.IsArchived)
                return Task.CompletedTask;
        }

        VoicePresenceChanged?.Invoke(this, notice);
        return Task.CompletedTask;
    }

    private Task OnProfileChangedAsync(ProfileChanged notice)
    {
        if (!_disposed && State == TextConnectionState.Connected && notice.UserId != Guid.Empty &&
            notice.AvatarVersion >= 0)
            ProfileChanged?.Invoke(this, notice);
        return Task.CompletedTask;
    }

    private Task OnMemberPresenceChangedAsync(MemberPresenceChanged notice)
    {
        if (!_disposed && State == TextConnectionState.Connected && notice.Version > 0)
            MemberPresenceChanged?.Invoke(this, notice);
        return Task.CompletedTask;
    }

    private async Task OnEventReceivedAsync(ChannelEventDto @event)
    {
        if (_disposed) return;
        if (@event.Type == ChannelEventType.ChannelChanged &&
            @event.Channel is { IsArchived: true } removed && removed.Id == @event.ScopeId &&
            (removed.IsTemporary || @event.ScopeSequence == long.MaxValue &&
                removed.Version == long.MaxValue && removed.Name == string.Empty))
        {
            lock (_scopeGate)
            {
                // A tombstone must never clear local data for a different or unknown channel.
                if (!_channels.TryGetValue(removed.Id, out var known) || known.Type != removed.Type ||
                    known.IsTemporary != removed.IsTemporary)
                {
                    Interlocked.Exchange(ref _refreshRequested, 1);
                    StartMetadataRefresh();
                    return;
                }
                // A deleted forum also owns open and previously visited topic scopes.
                if (removed.Type == ChannelType.Forum)
                {
                    var topics = _channels.Values
                        .Where(channel => channel is { Type: ChannelType.ForumPost } && channel.CategoryId == removed.Id)
                        .Select(channel => channel.Id).ToHashSet();
                    if (_retiredForumPosts.Remove(removed.Id, out var retired)) topics.UnionWith(retired);
                    foreach (var topic in topics)
                    {
                        if (_openedForumPost == topic) _openedForumPost = null;
                        _channels.TryRemove(topic, out _);
                        _notifications.RemoveParentScope(Context, topic);
                        ForgetDeletedScope(topic);
                        InvalidateScope(topic);
                    }
                }
                _channels.TryRemove(removed.Id, out _);
                ForgetDeletedScope(removed.Id);
                InvalidateScope(removed.Id);
                Interlocked.Exchange(ref _refreshRequested, 1);
                SnapshotChanged?.Invoke(this);
                StartMetadataRefresh();
            }

            return;
        }

        if (@event.Type is ChannelEventType.ChannelChanged or ChannelEventType.PermissionChanged)
        {
            lock (_scopeGate)
            {
                if (@event.ScopeSequence > 0 &&
                    @event.ScopeSequence <= _metadataSequences.GetValueOrDefault(@event.ScopeId)) return;
                RequestMetadataRefresh(@event);
                StartMetadataRefresh();
            }

            // SignalR dispatches incoming invocations in order. Never hold that queue
            // while replaying channels: the next permission/session revocation must run immediately.
            return;
        }

        lock (_scopeGate)
        {
            if (!IsReadableChannel(@event.ScopeId)) return;
            var refreshing = _bootstrapping || Volatile.Read(ref _refreshRequested) != 0;
            if (refreshing || _snapshotScopes.ContainsKey(@event.ScopeId) || RequiresLiveRecovery(@event.ScopeId) ||
                _unread.GetEventSequence(@event.ScopeId) < _events.GetAppliedSequence(@event.ScopeId))
            {
                BufferLiveEvent(@event);
                if (!refreshing && !_snapshotScopes.ContainsKey(@event.ScopeId) &&
                    !_recoveringScopes.Contains(@event.ScopeId)) StartGapRecovery(@event.ScopeId);
                return;
            }

            var current = _events.GetAppliedSequence(@event.ScopeId);
            if (@event.ScopeSequence > current + 1)
            {
                BufferLiveEvent(@event);
                StartGapRecovery(@event.ScopeId);
                return;
            }

            bool applied;
            try
            {
                applied = _events.TryApply(@event);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                                  or InvalidDataException)
            {
                BufferLiveEvent(@event);
                StartGapRecovery(@event.ScopeId);
                return;
            }

            if (applied)
            {
                ApplyChannelView(@event);
                if (@event.Type == ChannelEventType.ForumChanged)
                {
                    ApplyForumActivity(@event, true);
                }
                else if (@event.Message is { } message)
                {
                    var wasUnread = _unread.Apply(message, @event.ScopeSequence,
                        @event.Type == ChannelEventType.MessageCreated);
                    if (@event.Type == ChannelEventType.MessageCreated && wasUnread)
                        NotifyLiveMessage(message, @event.NotificationTarget);
                }

                _unread.Advance(@event.ScopeId, @event.ScopeSequence);
                PublishHistoryChanged(@event.ScopeId);
            }
            else if (ApplyLateSnapshotCreate(@event)) ChannelChanged?.Invoke(this, @event.ScopeId);
        }

        await DrainLiveBufferAsync(_lifetime.Token).ConfigureAwait(false);
    }

    private void NotifyLiveMessage(MessageDto message, bool? notificationTarget)
    {
        if (!ProfileNotificationSettingsLoaded ||
            !_notifications.ShouldNotify(Context, message, false, false, IsVisibleChannel(message.ChannelId), true,
                notificationTarget))
            return;
        NotificationRequested?.Invoke(this, message);
        DeliveryNotificationRequested?.Invoke(this,
            new TextNotificationRequest(message, _notifications.GetSound(message)));
    }

    private void StartMetadataRefresh()
    {
        lock (_scopeGate)
        {
            if (_disposed || _lifetime.IsCancellationRequested || _metadataRefreshRunning) return;
            _metadataRefreshRunning = true;
            var generation = _connectionGeneration;
            _metadataRefresh = Task.Run(() => RefreshMetadataAsync(generation));
        }
    }

    private async Task RefreshMetadataAsync(long generation)
    {
        try
        {
            await BootstrapAndReplayAsync(_lifetime.Token, true, generation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (generation != Volatile.Read(ref _connectionGeneration)) return;
            OperationFailed?.Invoke(this, exception);
            StartRecovery(generation);
        }
        finally
        {
            lock (_scopeGate)
            {
                _metadataRefreshRunning = false;
                if (State == TextConnectionState.Connected && Volatile.Read(ref _refreshRequested) != 0)
                    StartMetadataRefresh();
            }
        }
    }

    private Task OnTypingReceivedAsync(TypingEvent @event)
    {
        lock (_scopeGate)
        {
            if (@event.UserId == UserId || !IsReadableChannel(@event.ScopeId)) return Task.CompletedTask;
            _typing.Set(@event.ScopeId, @event.UserId, @event.DisplayName, @event.ExpiresAt, @event.IsTyping);
            ChannelChanged?.Invoke(this, @event.ScopeId);
        }

        return Task.CompletedTask;
    }

    private async Task RecoverGapAsync(Guid channelId, long generation)
    {
        try
        {
            await ReplayChannelAsync(channelId, _lifetime.Token, expectedGeneration: generation).ConfigureAwait(false);
            if (Volatile.Read(ref _refreshRequested) != 0)
                await BootstrapAndReplayAsync(_lifetime.Token, true, generation).ConfigureAwait(false);
            await DrainLiveBufferAsync(_lifetime.Token, generation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (generation != Volatile.Read(ref _connectionGeneration)) return;
            OperationFailed?.Invoke(this, exception);
            StartRecovery(generation);
        }
        finally
        {
            lock (_scopeGate)
            {
                _recoveringScopes.Remove(channelId);
                lock (_liveBufferGate)
                {
                    if (State == TextConnectionState.Connected && !_bootstrapping && IsReadableChannel(channelId) &&
                        !IsSnapshotLoading(channelId) && (_liveReplays.ContainsKey(channelId) ||
                                                          (_liveBuffer.TryGetValue(channelId, out var pending) &&
                                                           pending.Keys.Any(sequence =>
                                                               sequence > _events.GetAppliedSequence(channelId)))))
                        StartGapRecovery(channelId);
                }
            }
        }
    }

    private async Task DrainLiveBufferAsync(CancellationToken cancellationToken, long? expectedGeneration = null)
    {
        var generation = expectedGeneration ?? Volatile.Read(ref _connectionGeneration);
        await _drainGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Guid[] scopes;
            lock (_liveBufferGate)
            {
                scopes = [.. _liveBuffer.Keys.Union(_liveReplays.Keys)];
            }

            foreach (var scope in scopes)
            {
                // Each pass must bridge a known gap or fail. A later buffered event can
                // expose a second gap before any more live traffic reaches this channel.
                while (DrainUntilReplayRequired(scope, generation))
                    await ReplayChannelAsync(scope, cancellationToken, expectedGeneration: generation,
                        drainPending: true).ConfigureAwait(false);
            }
        }
        finally
        {
            _drainGate.Release();
            ResumeLiveRecovery();
        }
    }

    private bool IsReadableChannel(Guid scope)
    {
        return !_disposed && !_invalidatedScopes.ContainsKey(scope) &&
               _channels.TryGetValue(scope, out var channel) && channel.CanRead;
    }

    private static bool HasChat(ChannelSummary channel)
    {
        return channel.Type is ChannelType.Text or ChannelType.Forum or ChannelType.ForumPost || channel.IsTemporary;
    }

    private void RequestMetadataRefresh(ChannelEventDto @event)
    {
        _metadataSequences[@event.ScopeId] =
            Math.Max(_metadataSequences.GetValueOrDefault(@event.ScopeId), @event.ScopeSequence);
        // The current projection remains usable until a bootstrap confirms different permissions.
        Interlocked.Exchange(ref _refreshRequested, 1);
    }

    private void ForgetDeletedScope(Guid scope)
    {
        _metadataSequences.Remove(scope);
        _drafts.Clear(Context, scope);
        foreach (var pending in _outgoing.Get(Context, scope))
            _outgoing.MarkConfirmed(pending.ClientMessageId);
        ResetScopeProfile(scope, deleted: true);
    }

    private void InvalidateScope(Guid scope)
    {
        lock (_scopeGate)
        {
            RevokeRetiredForumPosts(scope);
            foreach (var topic in _unread.ClearUnopenedForumTopics(scope, null))
                _notifications.RemoveParentScope(Context, topic);
            InvalidateScopeCore(scope);
        }
    }

    private void InvalidateScopeCore(Guid scope)
    {
        _invalidatedScopes[scope] = 0;
        _outgoing.ClearReplyPreviews(Context, scope);
        ClearScopeProjection(scope, false);
        ScopeRevoked?.Invoke(this, scope);
        ChannelChanged?.Invoke(this, scope);
    }

    private void ClearScopeProjection(Guid scope, bool preserveUnread)
    {
        _events.ClearScope(scope);
        CancelChatFeatureScope(scope);
        _typing.Clear(scope);
        if (!preserveUnread) _unread.Clear(scope);
        _projections.Remove(scope);
        _historyPrimarySnapshots.Remove(scope);
        _historyViewports.Remove(scope);
        _historyProtectedMessages.Remove(scope);
        _pendingReactionRequests.RemoveWhere(request => request.ChannelId == scope);
        foreach (var messageId in _contentChanges.Where(pair => pair.Value.ChannelId == scope)
                     .Select(pair => pair.Key).ToArray())
            _contentChanges.Remove(messageId);
        foreach (var messageId in _reactionChanges.Where(pair => pair.Value.ChannelId == scope)
                     .Select(pair => pair.Key).ToArray())
            _reactionChanges.Remove(messageId);
        _projectionRevision++;
        _history.Remove(scope);
        _forumSnapshotTails.Remove(scope);
        lock (_liveBufferGate)
        {
            ClearBufferedScope(scope);
            _liveReplays.Remove(scope);
        }
    }

    private void ResetRolledBackScope(Guid scope, long boundary)
    {
        ResetScopeProfile(scope, deleted: false);
        _outgoing.ClearReplyPreviews(Context, scope);
        ClearScopeProjection(scope, false);
        _metadataSequences.Remove(scope);
        _events.ReplaceHistory(scope, [], boundary);
        _unread.Initialize(scope, boundary);
        var channel = _channels.GetValueOrDefault(scope);
        if (channel?.Type == ChannelType.Forum)
            foreach (var topic in _unread.ClearUnopenedForumTopics(scope, _openedForumPost))
            {
                _outgoing.ClearReplyPreviews(Context, topic);
                ResetScopeProfile(topic, deleted: false);
            }
        if (channel is { Type: ChannelType.ForumPost, CategoryId: { } forumId })
            _unread.SetForumParent(scope, forumId);
    }

    private void ApplyChannelView(ChannelEventDto @event)
    {
        if (@event.Channel is not { } changedChannel) return;
        var previous = _channels.GetValueOrDefault(changedChannel.Id);
        if (previous is not null && previous.Version > changedChannel.Version) return;
        // Replayed metadata can predate the current bootstrap's announcement designation.
        _channels[changedChannel.Id] = new ChannelSummary(
            changedChannel.Id, changedChannel.Name, changedChannel.Type, changedChannel.ParentId,
            changedChannel.Position, changedChannel.IsArchived, changedChannel.Version,
            previous?.CanRead ?? false, previous?.CanSend ?? false, changedChannel.MaxParticipants,
            changedChannel.MicrophoneBitrateKbps,
            previous?.Permissions ?? ChannelPermission.None, previous?.Settings,
            changedChannel.IsAfk,
            changedChannel.IsTemporary, changedChannel.TemporaryOwnerId,
            previous?.IsAnnouncement ?? changedChannel.IsAnnouncement,
            changedChannel.IconKey, previous?.EveryonePermissions);
    }

    private void OnConnectionStateChanged(bool connected)
    {
        if (_disposed || _sessionRevocationReason is not null) return;
        // ConnectAsync owns the successful transition, including the generation check and replay.
        if (!connected) StartRecovery();
    }

    private void StartRecovery(long? expectedGeneration = null)
    {
        bool startReconnect;
        lock (_scopeGate)
        {
            if (_disposed || _sessionRevocationReason is not null || _protocolRejected ||
                expectedGeneration.HasValue && expectedGeneration.Value != _connectionGeneration) return;
            RetirePendingPresence();
            _connectionGeneration++;
            _transportConnected = false;
            Volatile.Write(ref _routingRevision, 0);
            _reconnectPending = true;
            State = TextConnectionState.Reconnecting;
            startReconnect = _reconnectStarted == 0;
            if (startReconnect) _reconnectStarted = 1;
        }

        StateChanged?.Invoke(this);
        if (startReconnect) _ = ReconnectLoopAsync();
    }

    private void OnSessionRevoked(string? reason)
    {
        if (_disposed) return;
        var revocationReason = reason switch
        {
            ApiErrorCodes.Banned or ApiErrorCodes.Kicked or ApiErrorCodes.SessionExpired or "InvalidInstance" => reason,
            _ => ApiErrorCodes.SessionRevoked
        };
        lock (_scopeGate)
        {
            if (_sessionRevocationReason is not null) return;
            _sessionRevocationReason = revocationReason;
            RetirePendingPresence();
            ResetChatFeatureScopes();
            ServerPermissions = ChannelPermission.None;
            EveryoneServerPermissions = null;
            Volatile.Write(ref _autoModSettings, null);
            foreach (var channelId in _channels.Keys.ToArray()) InvalidateScope(channelId);
            State = TextConnectionState.Failed;
        }

        SessionRevoked?.Invoke(this, revocationReason);
        StateChanged?.Invoke(this);
        OperationFailed?.Invoke(this, new AppApiException(AppApiError.RequestFailed, revocationReason));
    }

    // A failed per-channel request can recover with a fresh bootstrap after a permission change.
    // An incompatible endpoint or response needs an explicit retry after the server is fixed.
    private static bool IsPermanentProtocolFailure(AppApiException failure) =>
        failure is
        { Code: AppApiError.Unreachable or AppApiError.RequestFailed, StatusCode: 404 or 405 or 410 or 426, ServerCode: null } ||
        failure.Code is AppApiError.InvalidAddress or AppApiError.InvalidResponse or AppApiError.IncompatibleServer &&
        !failure.IsRateLimited && failure.StatusCode is not >= 500;

    private async Task ReconnectLoopAsync()
    {
        try
        {
            var delay = TimeSpan.FromMilliseconds(250);
            TimeSpan? retryAfter = null;
            long attempt = 0;
            while (!_lifetime.IsCancellationRequested && _sessionRevocationReason is null)
                try
                {
                    await Task.Delay(ApiRetryDelay.WithJitter(delay, retryAfter), _timeProvider, _lifetime.Token)
                        .ConfigureAwait(false);
                    await StartConnectionAsync(true, _lifetime.Token, false, automaticAttempt: ++attempt)
                        .ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    if (_sessionRevocationReason is not null) return;
                    retryAfter = (exception as AppApiException)?.RetryAfter;
                    delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 10_000));
                }
        }
        finally
        {
            bool restart;
            lock (_scopeGate)
            {
                _reconnectStarted = 0;
                restart = _reconnectPending && !_disposed && !_lifetime.IsCancellationRequested &&
                          _sessionRevocationReason is null;
                if (restart) _reconnectStarted = 1;
            }

            // A disconnect after the successful attempt but before this handoff
            // belongs to a new loop, even when there are no heartbeat scopes.
            if (restart) _ = ReconnectLoopAsync();
        }
    }

    private async Task KeepProfileSettingsAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15), _timeProvider);
            while (await timer.WaitForNextTickAsync(_lifetime.Token).ConfigureAwait(false))
            {
                if (State != TextConnectionState.Connected) continue;
                await RetryPendingProfileSettingsAsync(_lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            OperationFailed?.Invoke(this, exception);
        }
    }

    private async Task RetryPendingProfileWritesAsync(CancellationToken cancellationToken)
    {
        foreach (var scopeId in _pendingReadPositions.Keys)
        {
            if (!IsProfileSyncScopeReadable(scopeId)) continue;
            try { await FlushPendingReadPositionAsync(scopeId, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                ClientFailureDiagnostics.Record(exception, "Text.ProfileSync", stage: "RetryReadPosition",
                    failureCode: "ProfileReadPositionUnavailable");
            }
        }

        foreach (var scopeId in _pendingChannelMutes.Keys)
        {
            if (!IsProfileSyncScopeReadable(scopeId)) continue;
            try { await FlushPendingChannelMuteAsync(scopeId, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                ClientFailureDiagnostics.Record(exception, "Text.ProfileSync", stage: "RetryChannelPreference",
                    failureCode: "ProfileStateUnavailable");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_scopeGate)
        {
            if (_disposed) return;
            _disposed = true;
            _events.EventApplied -= OnChatFeatureEventApplied;
            _events.MessageStored -= OnMessageStored;
            ResetChatFeatureScopes();
        }

        StopTrackingAttachmentSends();
        await _lifetime.CancelAsync();
        Task? metadataRefresh;
        lock (_scopeGate)
        {
            metadataRefresh = _metadataRefresh;
        }

        if (metadataRefresh is not null) await metadataRefresh.ConfigureAwait(false);
        _realtime.EventReceived -= OnEventReceivedAsync;
        _realtime.TypingReceived -= OnTypingReceivedAsync;
        _realtime.VoicePresenceChanged -= OnVoicePresenceChangedAsync;
        _realtime.ProfileChanged -= OnProfileChangedAsync;
        _realtime.MemberPresenceChanged -= OnMemberPresenceChangedAsync;
        _realtime.QuickNotificationReceived -= OnQuickNotificationReceivedAsync;
        _realtime.MemberModerationNoticeReceived -= OnMemberModerationNoticeReceivedAsync;
        _realtime.GameActivityChanged -= OnGameActivityChangedAsync;
        _realtime.ServerInfoChanged -= OnServerInfoChangedAsync;
        _realtime.ChannelParticipantChanged -= OnChannelParticipantChangedAsync;
        _realtime.MediaQualityChanged -= OnMediaQualityChangedAsync;
        _realtime.AfkSettingsChanged -= OnAfkSettingsChangedAsync;
        _realtime.ProfileSettingsChanged -= OnProfileSettingsChangedAsync;
        await DisposeAutoModerationAsync().ConfigureAwait(false);
        _realtime.ConnectionStateChanged -= OnConnectionStateChanged;
        _realtime.SessionRevoked -= OnSessionRevoked;
        await EnterTopicChangeAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await _realtime.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            ExitTopicChange();
        }

        if (_presenceLoop is not null) await _presenceLoop.ConfigureAwait(false);
        Task[] gapRecoveries;
        lock (_scopeGate)
        {
            gapRecoveries = [.. _gapRecoveryTasks];
        }

        await Task.WhenAll(gapRecoveries).ConfigureAwait(false);
        await JoinChatFeatureRefreshesAsync().ConfigureAwait(false);
        Task? gamePresence;
        lock (_gameLoopGate)
        {
            gamePresence = _gamePresenceLoop;
        }

        if (gamePresence is not null) await gamePresence.ConfigureAwait(false);
        await _unread.DisposeAsync().ConfigureAwait(false);
        Task? historyMaintenance;
        lock (_scopeGate)
        {
            historyMaintenance = _historyMaintenance;
        }

        if (historyMaintenance is not null) await historyMaintenance.ConfigureAwait(false);
        HistoryState[] historyOwners;
        lock (_scopeGate)
        {
            historyOwners = [.. _history.Values];
        }

        foreach (var owner in historyOwners)
        {
            await owner.Gate.WaitAsync().ConfigureAwait(false);
            owner.Gate.Release();
        }

        _events.Dispose();
        lock (_scopeGate)
        {
            _projections.Clear();
            _historyPrimarySnapshots.Clear();
            _history.Clear();
            _historyViewports.Clear();
            _historyProtectedMessages.Clear();
            ResetLiveBuffer();
        }

        _presence.Dispose();
        _topicLeaseGate.Dispose();
        _replayGate.Dispose();
        _connectionGate.Dispose();
        _drainGate.Dispose();
        _lifetime.Dispose();
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    private void ThrowIfSessionRevoked()
    {
        if (_sessionRevocationReason is { } reason) throw new AppApiException(AppApiError.RequestFailed, reason);
    }

    private void ThrowIfConnectionChanged(long generation)
    {
        if (generation != _connectionGeneration || !_transportConnected)
            throw new AppApiException(AppApiError.Unreachable);
    }
}

public enum TextConnectionState
{
    Disconnected,
    Connecting,
    Bootstrapping,
    Connected,
    Reconnecting,
    Failed
}

public sealed record TextNotificationRequest(MessageDto Message, AppSound Sound);
