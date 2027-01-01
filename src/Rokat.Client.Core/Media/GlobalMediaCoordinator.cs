using System.ComponentModel;
using System.Diagnostics;
using Rokat.Client.Core.Audio;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Media;
using Rokat.Media.Audio;
using Rokat.Media.Capture;
using Rokat.Media.Diagnostics;
using Rokat.Media.Input;
using Rokat.Media.Video;

namespace Rokat.Client.Core.Media;

public enum GlobalMediaState
{
    Idle,
    Joining,
    Connected,
    Reconnecting,
    Failed
}

public sealed record CurrentVoiceSession(
    ServerContextKey Server,
    string ServerName,
    Guid ChannelId,
    string ChannelName,
    Guid SessionId,
    string RoomId,
    bool IsAfk = false);

public sealed record VoiceDevices(IReadOnlyList<CaptureSource> Microphones, IReadOnlyList<CaptureSource> Outputs);

public sealed record VoiceSpeakingChanged(Guid UserId, bool IsSpeaking);

/// <summary>Owns one voice session across every server, independently of text selection and SignalR reconnect.</summary>
public sealed partial class GlobalMediaCoordinator : IAsyncDisposable
{
    /// <summary>Atomically scopes one accepted room snapshot to its originating server.</summary>
    private sealed record LiveVoicePresence(ServerContextKey Server, VoiceChannelPresenceDto Snapshot);

    private static readonly TimeSpan FirstRecoveryTimeout = TimeSpan.FromSeconds(4);
    private readonly IMediaSessionApi _api;
    private readonly IMediaSession _session;
    private readonly VoiceMediaCoordinator _voice;
    private readonly IAudioDeviceService _devices;
    // Serialize admissions even while an existing call still needs the media operations gate.
    private readonly SemaphoreSlim _roomJoins = new(1, 1);
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly SemaphoreSlim _outputReportOperations = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _requestSync = new();
    private readonly HashSet<object> _transitionMuteOwners = [];
    private readonly object _closingTransition = new();
    private readonly Lock _settingsSync = new();
    private readonly Lock _speakingSync = new();
    private readonly HashSet<string> _speakingByIdentity = new(StringComparer.Ordinal);
    private readonly Dictionary<(ServerContextKey Server, Guid User), float> _volumes = [];
    private readonly Task _synchronizationLoop;
    private readonly TimeSpan _refreshInterval;
    private (Guid SessionId, bool Deafened, string? WatchingScreenIdentity)? _reportedOutputState;
    private int _playbackStateInvalidated = 1;
    private int _disconnectRecoveryStarted;
    private string? _observedWatchingScreenIdentity;
    private LiveVoicePresence? _livePresence;
    private long _outputReportRevision;
    private int _outputReportPending;
    private int _playbackReportPending;
    private long _playbackReportRevision;
    private VoiceReportFailure? _lastOutputReportFailure;
    private VoiceReportFailure? _lastPlaybackReportFailure;
    private VoiceReportFailure? _lastWatchCleanupFailure;
    private readonly ClientActivityTracker _activity;
    private CancellationTokenSource? _pendingJoin;
    private Task<string?>? _roomDeparture;
    private CancellationTokenSource? _synchronizationCancellation;
    private bool _closeRequested;
    private ServerContextEntry? _entry;
    private string? _voiceAccessToken;
    private MediaSessionGrantResponse? _grant;
    private string _microphoneId = "default";
    private string? _outputId;
    private string? _requestedOutputId;
    private CancellationTokenSource? _outputRetryCancellation;
    private int _pendingOutputSelections;
    private bool _microphoneDeviceFailed;
    private bool _outputDeviceFailed;
    private volatile bool _otherAudioWorkerFailed;
    private bool _changingRoom;
    private int _disposed;
    private readonly Lock _disposeSync = new();
    private Task? _disposeTask;

    public GlobalMediaCoordinator(IMediaSessionApi api, IMediaSession session, VoiceMediaCoordinator voice,
        IAudioDeviceService devices,
        TimeSpan? refreshInterval = null, VideoMediaCoordinator? video = null, ClientActivityTracker? activity = null)
    {
        _api = api ?? throw new ArgumentNullException(nameof(api));
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _voice = voice ?? throw new ArgumentNullException(nameof(voice));
        _devices = devices ?? throw new ArgumentNullException(nameof(devices));
        Video = video;
        _activity = activity ?? ClientActivityTracker.Shared;
        _refreshInterval = refreshInterval ?? TimeSpan.FromSeconds(3);
        if (_refreshInterval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(refreshInterval));
        _session.StateChanged += OnMediaStateChanged;
        _session.Disconnected += OnMediaDisconnected;
        _voice.WorkerFailed += OnWorkerFailed;
        _voice.SpeakingChanged += OnSpeakingChanged;
        _voice.NoiseSuppressionChanged += OnNoiseSuppressionChanged;
        _voice.SpeechActivationChanged += OnSpeechActivationChanged;
        if (Video is not null) Video.Changed += OnVideoChanged;
        _synchronizationLoop = Task.Run(KeepSynchronizedAsync);
    }

    public event Action<GlobalMediaCoordinator>? Changed;
    public event Action<VoiceSpeakingChanged>? SpeakingChanged;
    public event Action? RemoteSpeechChanged;

    /// <summary>Reports remote microphone speech even before the participant HTTP snapshot arrives.</summary>
    public bool HasRemoteSpeech
    {
        get
        {
            lock (_speakingSync)
            {
                return _speakingByIdentity.Any(identity => identity.Length != 0);
            }
        }
    }

    public float MicrophoneLevel => _voice.MicrophoneLevel;
    public SpeechActivationState SpeechActivationState => _voice.SpeechActivationState;
    public CurrentVoiceSession? CurrentVoice { get; private set; }
    public GlobalMediaState State { get; private set; }
    public string? ErrorCode { get; private set; }
    public VoiceChannelStateResponse? VoiceState { get; private set; }
    public IReadOnlyList<VoiceParticipantResponse> Participants => MergePresenceParticipants();
    public bool IsMuted { get; private set; }
    public bool IsDeafened { get; private set; }
    public bool IsPushToTalkEnabled { get; private set; }
    public bool IsPushToTalkPressed { get; private set; }
    public bool CanPublishMicrophone => _directCall is not null || _grant?.PublishSources.Contains("microphone", StringComparer.Ordinal) == true;

    public bool CanPublishScreen =>
        _directCall is not null ||
        _grant?.AllowedPublishSources.Contains("screen_share", StringComparer.Ordinal) == true;

    public bool CanPublishScreenAudio =>
        _directCall is not null ||
        _grant?.AllowedPublishSources.Contains("screen_share_audio", StringComparer.Ordinal) == true;

    public ServerMediaQualityDto? QualityPolicy => _grant?.QualityPolicy;

    public int MicrophoneBitrateKbps =>
        _grant?.MicrophoneBitrateKbps ?? MediaQualityPolicy.DefaultMicrophoneBitrateKbps;

    /// <summary>Identifies the locally admitted media participant before asynchronous voice presence reaches the client.</summary>
    public string? LocalParticipantIdentity => _grant?.Identity;

    public string? ScreenShareStopReason => _grant?.ScreenShareStopReason;

    public DateTimeOffset? ServerUtcNow => _entry is { } entry
        ? (_api as IServerClock)?.GetServerUtcNow(entry.ServerAddress)
        : null;

    public bool IsMicrophonePublishing => _voice.IsMicrophonePublishing;
    public VoiceNoiseSuppressionState NoiseSuppressionState => _voice.NoiseSuppressionState;
    public IReadOnlyList<MediaRemoteTrack> RemoteTracks => Video?.RemoteTracks ?? [];
    public VideoMediaCoordinator? Video { get; }

    /// <summary>Applies a newer text-transport presence snapshot only to the active matching voice room.</summary>
    public void ApplyVoicePresence(ServerContextKey server, VoiceChannelPresenceDto snapshot)
    {
        if (CurrentVoice is not { } voice || voice.Server != server || voice.ChannelId != snapshot.ChannelId ||
            voice.RoomId != snapshot.RoomId ||
            snapshot.Participants.All(participant => participant.SessionId != voice.SessionId)) return;
        var previous = Volatile.Read(ref _livePresence);
        if (previous is not null && previous.Server == server && previous.Snapshot.ChannelId == voice.ChannelId &&
            previous.Snapshot.Epoch == snapshot.Epoch && snapshot.Revision <= previous.Snapshot.Revision) return;
        if (VoiceState is { } state && state.ChannelId == voice.ChannelId && state.Epoch == snapshot.Epoch &&
            snapshot.Revision <= state.Revision) return;
        Volatile.Write(ref _livePresence, new LiveVoicePresence(server, snapshot));
        PublishChanged();
    }

    private IReadOnlyList<VoiceParticipantResponse> MergePresenceParticipants()
    {
        var source = VoiceState?.Participants ?? [];
        var live = Volatile.Read(ref _livePresence);
        if (CurrentVoice is not { } voice || live is null || live.Server != voice.Server ||
            live.Snapshot.ChannelId != voice.ChannelId || live.Snapshot.RoomId != voice.RoomId ||
            (VoiceState is { } state && state.Epoch == live.Snapshot.Epoch &&
             live.Snapshot.Revision < state.Revision)) return source;
        return live.Snapshot.Participants;
    }

    /// <summary>Reads native RTC counters when the selected media adapter exposes them.</summary>
    public async Task<MediaTransportDiagnostics?> GetDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        if (_session is not IMediaDiagnostics diagnostics) return null;
        var snapshot = await diagnostics.GetDiagnosticsAsync(cancellationToken).ConfigureAwait(false);
        List<MediaQueueDiagnostics> queues = [.. snapshot.Queues ?? [], .. _voice.GetQueueDiagnostics()];
        if (Video is not null) queues.AddRange(Video.GetQueueDiagnostics());
        return snapshot with { Queues = queues, Audio = _voice.GetAudioPipelineDiagnostics() };
    }

    public Task JoinAsync(ServerContextEntry entry, Guid channelId, string channelName,
        CancellationToken cancellationToken = default) =>
        JoinAsync(entry, channelId, channelName, false, cancellationToken);

    /// <summary>Obtains admission before switching the shared capture pipeline to the requested room.</summary>
    public Task JoinAsync(ServerContextEntry entry, Guid channelId, string channelName,
        bool isAfk, CancellationToken cancellationToken = default) =>
        JoinAsync(entry, channelId, channelName, isAfk, new MediaJoinProgress(), cancellationToken);

    public Task JoinAsync(ServerContextEntry entry, Guid channelId, string channelName, bool isAfk,
        MediaJoinProgress progress, CancellationToken cancellationToken) =>
        JoinCoreAsync(entry, channelId, channelName, isAfk, progress, cancellationToken);

    /// <summary>Creates a room after obtaining a single server admission, preserving current media until admission succeeds.</summary>
    public Task<CreateTemporaryRoomResponse?> CreateTemporaryRoomAsync(ServerContextEntry entry, string name,
        CancellationToken cancellationToken = default) =>
        CreateTemporaryRoomAsync(entry, name, new MediaJoinProgress(), cancellationToken);

    public async Task<CreateTemporaryRoomResponse?> CreateTemporaryRoomAsync(ServerContextEntry entry, string name,
        MediaJoinProgress progress, CancellationToken cancellationToken)
    {
        return await JoinCoreAsync(entry, Guid.Empty, name, false, progress, cancellationToken,
            new CreateTemporaryRoomRequest(Guid.NewGuid(), name)).ConfigureAwait(false);
    }

    private async Task<CreateTemporaryRoomResponse?> JoinCoreAsync(ServerContextEntry entry, Guid channelId,
        string channelName, bool isAfk, MediaJoinProgress progress, CancellationToken cancellationToken,
        CreateTemporaryRoomRequest? temporaryRequest = null)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(progress);
        progress.Stage = MediaJoinStage.Admission;
        if (channelId == Guid.Empty && temporaryRequest is null)
            throw new ArgumentException("Voice channel is required.", nameof(channelId));
        ArgumentException.ThrowIfNullOrWhiteSpace(channelName);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var registered = false;
        DirectCallReservation? call;
        try
        {
            lock (_requestSync)
            {
                request.Token.ThrowIfCancellationRequested();
                call = _reservedDirectCall;
                if ((_directCall is not null || call is not null) && call?.EndCall is null)
                    throw new InvalidOperationException("Сначала завершите личный звонок.");
                var previous = _pendingJoin;
                registered = true;
                if (call is null)
                {
                    _transitionMuteOwners.Add(request);
                    _voice.SetTransitionMuted(true);
                    _closeRequested = false;
                    _synchronizationCancellation?.Cancel();
                }
                _pendingJoin = request;
                previous?.Cancel();
            }

            await _roomJoins.WaitAsync(request.Token).ConfigureAwait(false);
        }
        catch
        {
            if (registered) ReleaseJoinTransition(request);
            throw;
        }

        try
        {
            return await JoinRegisteredRoomAsync(entry, channelId, channelName, isAfk, progress, request,
                temporaryRequest, call).ConfigureAwait(false);
        }
        finally
        {
            ReleaseJoinTransition(request);
            _roomJoins.Release();
        }
    }

    private async Task<CreateTemporaryRoomResponse?> JoinRegisteredRoomAsync(ServerContextEntry entry, Guid channelId,
        string channelName, bool isAfk, MediaJoinProgress progress, CancellationTokenSource request,
        CreateTemporaryRoomRequest? temporaryRequest, DirectCallReservation? call)
    {
        var ownsMedia = call is null;
        if (ownsMedia) await _operations.WaitAsync(request.Token).ConfigureAwait(false);
        var previousLocalSessionId = ownsMedia ? _grant?.SessionId ?? CurrentVoice?.SessionId : null;
        var previousState = ownsMedia ? State : GlobalMediaState.Idle;
        var previousErrorCode = ownsMedia ? ErrorCode : null;
        var previousEntry = ownsMedia ? _entry : null;
        string? joiningToken = null;
        Guid? acquiredSessionId = null;
        Guid? expectedExistingSessionId = null;
        var localMediaClosed = false;
        try
        {
            ThrowIfDisposed();
            request.Token.ThrowIfCancellationRequested();
            CreateTemporaryRoomResponse? temporary = null;
            MediaSessionGrantResponse? grant = null;
            AfkStateResponse? afk = null;
            // A manual join may replace only the admission observed for this profile. If another
            // device wins the race, leave its newer session alone until the user tries again.
            joiningToken = AccessToken(entry);
            var existing = await _api.GetCurrentMediaSessionAsync(entry.ServerAddress, joiningToken, request.Token)
                .ConfigureAwait(false);
            request.Token.ThrowIfCancellationRequested();
            expectedExistingSessionId = existing?.SessionId;

            if (ownsMedia) StartRoomTransition();
            request.Token.ThrowIfCancellationRequested();
            RequireSameLogin(entry, joiningToken);
            if (isAfk)
            {
                afk = await ((IAfkApi)_api).EnterAfkAsync(entry.ServerAddress, joiningToken,
                    new EnterAfkRequest(Guid.NewGuid(), channelId, expectedExistingSessionId),
                    _lifetime.Token).ConfigureAwait(false);
                var placement = afk.Placement ?? throw new AppApiException(AppApiError.InvalidResponse);
                if (placement.ChannelId != channelId)
                    throw new AppApiException(AppApiError.InvalidResponse);
                acquiredSessionId = placement.SessionId;
            }
            else if (temporaryRequest is not null)
            {
                temporary = await _api.CreateTemporaryRoomAsync(entry.ServerAddress, joiningToken,
                    temporaryRequest with { ExpectedExistingSessionId = expectedExistingSessionId },
                    _lifetime.Token).ConfigureAwait(false);
                grant = temporary.Grant;
                channelId = temporary.Channel.Id;
                channelName = temporary.Channel.Name;
                acquiredSessionId = grant.SessionId;
            }
            else
            {
                grant = await _api.EnterMediaSessionAsync(entry.ServerAddress, joiningToken,
                    new EnterMediaSessionRequest(Guid.NewGuid(), channelId, expectedExistingSessionId),
                    _lifetime.Token).ConfigureAwait(false);
                acquiredSessionId = grant.SessionId;
            }

            request.Token.ThrowIfCancellationRequested();
            RequireSameLogin(entry, joiningToken);
            await using var preparedRoom = call is not null && grant is not null
                ? await PrepareRoomDuringCallAsync(entry, grant, progress, request.Token).ConfigureAwait(false)
                : null;
            if (call?.EndCall is { } endCall)
            {
                request.Token.ThrowIfCancellationRequested();
                RequireSameLogin(entry, joiningToken);
                progress.Stage = MediaJoinStage.LeavePreviousRoom;
                // Ending the call commits the switch. A later cancellation must still prevent publication
                // in an abandoned room. The call owner takes _operations to release local capture.
                await endCall(call.Id, request.Token).ConfigureAwait(false);
                await _operations.WaitAsync(request.Token).ConfigureAwait(false);
                ownsMedia = true;
                lock (_requestSync)
                {
                    request.Token.ThrowIfCancellationRequested();
                    if (_directCall is not null || _reservedDirectCall is not null || CurrentVoice is not null)
                        throw new OperationCanceledException("The active call changed during room admission.");
                    if (ErrorCode == "MediaCleanupFailed")
                        throw new AppApiException(AppApiError.RequestFailed, ErrorCode);
                    _transitionMuteOwners.Add(request);
                    _voice.SetTransitionMuted(true);
                    _closeRequested = false;
                }
                StartRoomTransition();
            }
            else
            {
                var transferredPreviousLocalSession = expectedExistingSessionId.HasValue &&
                                                       previousLocalSessionId == expectedExistingSessionId;
                progress.Stage = MediaJoinStage.LeavePreviousRoom;
                await CloseCurrentCoreAsync(leaveServer: !transferredPreviousLocalSession).ConfigureAwait(false);
            }
            localMediaClosed = true;
            _voiceAccessToken = joiningToken;
            _entry = entry;
            _entry.PropertyChanged += OnContextChanged;
            if (isAfk)
            {
                var placement = afk?.Placement ?? throw new AppApiException(AppApiError.InvalidResponse);
                CurrentVoice = new CurrentVoiceSession(entry.Key, entry.ServerName, placement.ChannelId, placement.Name,
                    placement.SessionId, string.Empty, true);
                RequireSameLogin(entry, joiningToken);
            }
            else
            {
                _grant = grant ?? throw new AppApiException(AppApiError.InvalidResponse);
                CurrentVoice = new CurrentVoiceSession(entry.Key, entry.ServerName, channelId, channelName,
                    _grant.SessionId, _grant.RoomId);
                RequireSameLogin(entry, joiningToken);
                await TryConnectGrantCoreAsync(_grant, fastRecovery: false, progress, request.Token,
                    preparedRoom: preparedRoom).ConfigureAwait(false);
                request.Token.ThrowIfCancellationRequested();
            }
            progress.Stage = MediaJoinStage.Presence;
            await RefreshPresenceCoreAsync(request.Token).ConfigureAwait(false);
            request.Token.ThrowIfCancellationRequested();
            lock (_requestSync)
            {
                request.Token.ThrowIfCancellationRequested();
                ReleaseJoinTransition(request, true);
                State = GlobalMediaState.Connected;
            }

            PublishChanged();
            return temporary;
        }
        catch (Exception error)
        {
            var cancelled = request.IsCancellationRequested || error is OperationCanceledException;
            var failedSessionId = localMediaClosed ? _grant?.SessionId ?? acquiredSessionId : acquiredSessionId;
            if (!localMediaClosed && acquiredSessionId is { } lateSessionId)
            {
                await LeaveLateAdmissionAsync(entry, lateSessionId, joiningToken).ConfigureAwait(false);
                if (previousLocalSessionId == expectedExistingSessionId && previousEntry is not null)
                {
                    await CloseCurrentCoreAsync(leaveServer: false).ConfigureAwait(false);
                    localMediaClosed = true;
                }
            }

            // A failed preflight must not overwrite the current call's state or error.
            if (call is not null && !localMediaClosed) throw;
            if (localMediaClosed)
                await CloseCurrentCoreAsync().ConfigureAwait(false);
            State = localMediaClosed ? cancelled ? GlobalMediaState.Idle : GlobalMediaState.Failed : previousState;
            if (cancelled) ErrorCode = localMediaClosed ? null : previousErrorCode;
            else
            {
                ErrorCode = MediaJoinFailure.GetCode(error, progress.Stage);
                ClientFailureDiagnostics.Record(error, "Voice.Join", instanceId: entry.Key.InstanceId,
                    channelId: channelId, sessionId: failedSessionId, stage: progress.Stage.ToString(),
                    failureCode: error is AppApiException api && !ApiErrorCodes.IsKnown(api.ServerCode)
                        ? api.Code.ToString() : ErrorCode);
            }
            PublishChanged();
            throw;
        }
        finally
        {
            if (ownsMedia)
            {
                _changingRoom = false;
                _operations.Release();
            }
        }

        void StartRoomTransition()
        {
            _changingRoom = true;
            State = GlobalMediaState.Joining;
            ErrorCode = null;
            PublishChanged();
        }
    }

    public Task LeaveAsync(CancellationToken cancellationToken = default) =>
        BeginRoomDeparture(null, cancellationToken);

    private Task<string?> BeginRoomDeparture(DirectCallReservation? call, CancellationToken cancellationToken)
    {
        lock (_requestSync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (call is not null)
            {
                ThrowIfDisposed();
                if (_directCall is not null || (_reservedDirectCall is { } owner && owner.Id != call.Id))
                    throw new InvalidOperationException("Media capture is already in use.");
                _reservedDirectCall = call;
            }

            // A late room action must never disconnect an active or about-to-connect personal call.
            var ownsDeparture = call is not null
                ? CurrentVoice is not null || _pendingJoin is not null
                : _reservedDirectCall is null && _directCall is null;
            if (!ownsDeparture && call is null) _pendingJoin?.Cancel();
            var departing = _roomDeparture is { IsCompleted: false };
            if (ownsDeparture)
            {
                BeginClosing();
                if (!departing) _roomDeparture = Task.Run(LeaveRoomCoreAsync);
            }
            return (ownsDeparture || departing ? _roomDeparture : null) ?? Task.FromResult<string?>(null);
        }
    }

    private async Task<string?> LeaveRoomCoreAsync()
    {
        // An in-flight renewal can hold the operation gate while waiting for the application server.
        // Retire local capture immediately; the late grant is cleaned up when its request returns.
        await StopLocalMediaImmediatelyAsync().ConfigureAwait(false);
        // Once an explicit leave begins, a cancelled UI wait must not abandon local cleanup.
        await _operations.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            _changingRoom = true;
            var error = ErrorCode = await CloseCurrentCoreAsync().ConfigureAwait(false);
            State = GlobalMediaState.Idle;
            PublishChanged();
            return error;
        }
        finally
        {
            _changingRoom = false;
            _operations.Release();
        }
    }

    /// <summary>Reconnect obtains current server authorization and never reuses a stored media token.</summary>
    public Task ReconnectAsync(CancellationToken cancellationToken = default)
    {
        return SynchronizeAsync(true, cancellationToken);
    }

    public Task SynchronizeAsync(CancellationToken cancellationToken = default)
    {
        return SynchronizeAsync(false, cancellationToken);
    }

    /// <summary>Rechecks the room grant after a private notice without treating the notice as authorization.</summary>
    public Task RefreshAfterModerationAsync(ServerContext context)
    {
        if (Volatile.Read(ref _disposed) != 0 || CurrentVoice is not { } voice ||
            !ReferenceEquals(_entry?.Context, context)) return Task.CompletedTask;
        return ObserveSynchronizeAsync((context, voice.SessionId));
    }

    private async Task SynchronizeAsync(bool reconnect, CancellationToken cancellationToken,
        (ServerContext Context, Guid SessionId)? moderation = null)
    {
        ThrowIfDisposed();
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _operations.WaitAsync(operation.Token).ConfigureAwait(false);
        try
        {
            // A notice queued behind a switch or rotation belongs to the previous admission.
            if (moderation is { } expected &&
                (CurrentVoice?.SessionId != expected.SessionId || _entry is not { } entry ||
                 !ReferenceEquals(entry.Context, expected.Context) || !OwnsVoice(entry))) return;

            lock (_requestSync)
            {
                if (_closeRequested || (_pendingJoin is not null && _directCall is null)) return;
                _synchronizationCancellation = operation;
            }

            if (_directCall is not null)
            {
                await RetryOutputDeviceAsync(operation.Token).ConfigureAwait(false);
                await RestoreDirectCallMicrophoneAsync(operation.Token).ConfigureAwait(false);
                return;
            }

            // Keep both attempts under the same gate. A queued timer tick cannot interleave,
            // and the retry must check current membership before requesting a fresh grant.
            if (!await TrySynchronizeCoreAsync(reconnect, allowFastRecovery: !reconnect, cancellationToken: operation.Token)
                    .ConfigureAwait(false))
            {
                operation.Token.ThrowIfCancellationRequested();
                if (!await TrySynchronizeCoreAsync(reconnect: false, allowFastRecovery: false, cancellationToken: operation.Token)
                        .ConfigureAwait(false))
                    await EndDeniedCoreAsync(GrantExpired() ? "AdmissionExpired" : "MediaSessionConflict")
                        .ConfigureAwait(false);
            }

            // Check the room admission before waiting on an audio driver.
            await RetryOutputDeviceAsync(operation.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_requestSync)
            {
                if (ReferenceEquals(_synchronizationCancellation, operation))
                    _synchronizationCancellation = null;
            }

            _changingRoom = false;
            _operations.Release();
        }
    }

    /// <summary>Returns false if a failed transport or stale renewal needs an immediate new membership check.</summary>
    private async Task<bool> TrySynchronizeCoreAsync(bool reconnect, bool allowFastRecovery, CancellationToken cancellationToken)
    {
        var collectedAdmission = false;
        var retireRemoteViewing = false;
        var localMediaRetired = false;
        var reconnectAttempted = false;
        MediaJoinProgress? progress = null;
        try
        {
            if (_entry is null) return true;
            var entry = _entry;
            if (!OwnsVoice(entry))
            {
                await EndDeniedCoreAsync("SessionRevoked").ConfigureAwait(false);
                return true;
            }

            var token = _voiceAccessToken!;
            if (CurrentVoice is { IsAfk: true })
            {
                var silent = await ((IAfkApi)_api)
                    .GetAfkStateAsync(entry.ServerAddress, token, cancellationToken).ConfigureAwait(false);
                RequireSameLogin(entry, token);
                await ApplyAfkStateCoreAsync(silent, cancellationToken).ConfigureAwait(false);
                await RefreshPresenceCoreAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }

            if (_grant is null) return true;
            cancellationToken.ThrowIfCancellationRequested();
            var status = await _api.GetMediaSessionStatusAsync(entry.ServerAddress, token, _grant.SessionId,
                cancellationToken).ConfigureAwait(false);
            RequireSameLogin(entry, token);
            if (status.AfkPlacement is { } afkPlacement)
            {
                await ApplyAfkStateCoreAsync(
                        new AfkStateResponse(new AfkSettingsDto(afkPlacement.ChannelId, afkPlacement.Name),
                            afkPlacement),
                        cancellationToken)
                    .ConfigureAwait(false);
                await RefreshPresenceCoreAsync(cancellationToken).ConfigureAwait(false);
                return true;
            }

            var disposition = MediaSessionPolicy.AssessStatus(_grant.ChannelId, status);
            switch (disposition)
            {
                case MediaSessionDisposition.Invalid:
                    throw new AppApiException(AppApiError.InvalidResponse);
                case MediaSessionDisposition.Denied:
                    {
                        if (status.RevocationReason == "SessionReplaced")
                        {
                            _changingRoom = true;
                            await CloseCurrentCoreAsync(leaveServer: false).ConfigureAwait(false);
                            State = GlobalMediaState.Idle;
                            ErrorCode = null;
                            PublishChanged();
                        }
                        else
                            await EndDeniedCoreAsync(status.RevocationReason ?? "MediaSessionRevoked").ConfigureAwait(false);
                        return true;
                    }
                case MediaSessionDisposition.Continue:
                case MediaSessionDisposition.Rotate:
                default:
                    break;
            }

            var oldGrant = _grant;
            // A confirmed stop still applies if the subsequent admission request fails.
            if (status.ScreenShareStopReason is not null || status.MovedToChannelId is not null)
                await StopRetainedScreenAsync().ConfigureAwait(false);
            if (status.MovedToChannelId is { } destination && destination != oldGrant.ChannelId)
                _moderatorMovePending = true;
            if (disposition == MediaSessionDisposition.Rotate)
            {
                // Rotation closes every local worker before permission-checked reauthorization.
                _changingRoom = true;
                State = GlobalMediaState.Reconnecting;
                PublishChanged();
                await RetireLocalMediaForReconnectAsync(clearVideoSelection: true).ConfigureAwait(false);
                localMediaRetired = true;
            }

            var grant = await EnterAfterStatusAsync(entry, token, oldGrant, status).ConfigureAwait(false);
            if (grant is null)
            {
                // Do not keep publishing on a superseded admission if the next status read is slow or fails.
                if (!localMediaRetired)
                {
                    _changingRoom = true;
                    State = GlobalMediaState.Reconnecting;
                    PublishChanged();
                    await RetireLocalMediaForReconnectAsync(clearVideoSelection: true).ConfigureAwait(false);
                }
                return false;
            }
            var previousIdentity = GrantIdentity(oldGrant);
            var nextIdentity = GrantIdentity(grant);
            var roomChanged = MediaSessionPolicy.RoomChanged(previousIdentity, nextIdentity);
            if (grant.ChannelId != oldGrant.ChannelId || grant.ScreenShareStopReason is not null)
                await StopRetainedScreenAsync().ConfigureAwait(false);
            retireRemoteViewing = roomChanged;
            // The transport can close while the status or grant request is in flight.
            var disconnected = _session.State == MediaConnectionState.Disconnected;
            var voiceStarted = _voice.IsStarted;
            var mustConnect = MediaSessionPolicy.RequiresReconnect(reconnect, disposition, voiceStarted,
                disconnected, previousIdentity, nextIdentity);
            _grant = grant;
            collectedAdmission = true;
            if (CurrentVoice is { } current)
                CurrentVoice = current with
                {
                    SessionId = grant.SessionId,
                    RoomId = grant.RoomId,
                    ServerName = entry.ServerName,
                    ChannelId = grant.ChannelId,
                    ChannelName = status.MovedToChannelName ?? current.ChannelName
                };
            cancellationToken.ThrowIfCancellationRequested();
            if (mustConnect)
            {
                _changingRoom = true;
                State = GlobalMediaState.Reconnecting;
                PublishChanged();
                if (!localMediaRetired)
                {
                    // Retire old viewing even if the caller cancels after accepting a new room grant.
                    await RetireLocalMediaForReconnectAsync(roomChanged).ConfigureAwait(false);
                    localMediaRetired = true;
                }

                reconnectAttempted = true;
                var fastRecovery = allowFastRecovery && disconnected && voiceStarted && !roomChanged;
                progress = new MediaJoinProgress();
                if (!await TryConnectGrantCoreAsync(grant, fastRecovery, progress, cancellationToken, synchronizing: true)
                        .ConfigureAwait(false)) return false;
                progress.Stage = MediaJoinStage.Presence;
            }
            else
            {
                // Restoring an authorized remote reader must not depend on local capture succeeding.
                if (_session.State == MediaConnectionState.Connected) _voice.RetryRemotePlayback();

                // Retire a revoked microphone before video can wait on publication acknowledgement.
                // Conversely, stop revoked video before attempting to open a newly permitted microphone.
                Exception? sourceError = null;
                var allowMicrophone = grant.PublishSources.Contains("microphone", StringComparer.Ordinal);
                if (!allowMicrophone) await ApplyVoiceAsync().ConfigureAwait(false);
                if (Video is not null)
                    try
                    {
                        await Video.UpdatePermissionsAsync(grant.PublishSources, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        sourceError ??= error;
                    }

                if (allowMicrophone) await ApplyVoiceAsync().ConfigureAwait(false);
                if (sourceError is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(sourceError).Throw();

                async Task ApplyVoiceAsync()
                {
                    try
                    {
                        await ApplyMicrophoneGrantAsync(grant, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception error)
                    {
                        sourceError ??= error;
                    }
                }
            }

            ErrorCode = AudioDeviceError;
            await RefreshPresenceCoreAsync(cancellationToken).ConfigureAwait(false);
            State = _session.State == MediaConnectionState.Connected
                ? GlobalMediaState.Connected
                : GlobalMediaState.Reconnecting;
            PublishChanged();
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!collectedAdmission) throw;

            bool closeRequested;
            lock (_requestSync)
            {
                closeRequested = _closeRequested || _pendingJoin is not null || _lifetime.IsCancellationRequested;
            }

            if (closeRequested)
            {
                await CloseCurrentCoreAsync().ConfigureAwait(false);
                State = GlobalMediaState.Idle;
            }
            else
            {
                // Cancelling one refresh does not leave voice. Retain its accepted admission
                // and publication intent so the next refresh can recover the stopped workers.
                _changingRoom = true;
                if (!localMediaRetired || reconnectAttempted)
                    await RetireLocalMediaForReconnectAsync(retireRemoteViewing).ConfigureAwait(false);
                if (_grant is { } accepted) await RestrictRecoveryAsync(accepted).ConfigureAwait(false);

                State = GlobalMediaState.Reconnecting;
            }

            PublishChanged();

            throw;
        }
        catch (Exception error)
        {
            var terminal = error is AppApiException
            {
                ServerCode: ApiErrorCodes.Forbidden or ApiErrorCodes.SessionRevoked or
                ApiErrorCodes.SessionExpired or ApiErrorCodes.ArchivedChannel or ApiErrorCodes.ChannelNotFound or
                "MediaJoinRestricted" or "MediaDisabled" or "MediaSessionRevoked"
            };
            var code = MediaJoinFailure.GetCode(error, progress?.Stage);
            if (terminal || GrantExpired())
            {
                await EndDeniedCoreAsync(code).ConfigureAwait(false);
            }
            else
            {
                ErrorCode = code;
                PublishChanged();
            }

            if (terminal) return true;
            throw;
        }
    }

    /// <summary>Refreshes only the membership confirmed by this login, without adopting another device's session.</summary>
    private async Task<MediaSessionGrantResponse?> EnterAfterStatusAsync(ServerContextEntry entry, string token,
        MediaSessionGrantResponse previous, MediaSessionStatusResponse status)
    {
        _lifetime.Token.ThrowIfCancellationRequested();
        RequireSameLogin(entry, token);
        try
        {
            var grant = await _api.RecoverMediaSessionAsync(entry.ServerAddress, token,
                status.MovedToChannelId ?? previous.ChannelId, previous.SessionId, _lifetime.Token).ConfigureAwait(false);
            if (grant.SessionId != previous.SessionId && !OwnsVoice(entry))
                await LeaveLateAdmissionAsync(entry, grant.SessionId, token).ConfigureAwait(false);
            RequireSameLogin(entry, token);
            return grant;
        }
        catch (AppApiException error) when (error.ServerCode == "MediaSessionConflict")
        {
            return null;
        }
    }

    private async Task ApplyMicrophoneGrantAsync(MediaSessionGrantResponse grant, CancellationToken cancellationToken)
    {
        var allowed = grant.PublishSources.Contains("microphone", StringComparer.Ordinal);
        if (!allowed) await _voice.SetPublicationAllowedAsync(false, cancellationToken).ConfigureAwait(false);
        await _voice.SetMicrophoneBitrateAsync(grant.MicrophoneBitrateKbps, cancellationToken)
            .ConfigureAwait(false);
        if (allowed && _session.State == MediaConnectionState.Connected)
            await EnsureMicrophoneAsync(cancellationToken).ConfigureAwait(false);
    }

    private string? AudioDeviceError
    {
        get
        {
            if (_outputDeviceFailed || _otherAudioWorkerFailed || _voice.HasRemotePlaybackFailure ||
                CanPublishMicrophone && (_voice.HasPlaybackReferenceFailure || _microphoneDeviceFailed))
                return "AudioDeviceUnavailable";
            return CanPublishMicrophone && _session.State == MediaConnectionState.Connected &&
                   _voice.IsStarted && !_voice.IsMicrophonePublishing ? "MicrophoneUnavailable" : null;
        }
    }

    private async Task EnsureMicrophoneAsync(CancellationToken cancellationToken)
    {
        await _voice.SetPublicationAllowedAsync(true, cancellationToken).ConfigureAwait(false);
        if (_voice.IsMicrophonePublishing) _microphoneDeviceFailed = false;
    }

    private Task StopRetainedScreenAsync() =>
        Video is { } video && (video.IsScreenPublishing || video.RequestedScreenQuality is not null)
            ? video.StopScreenAsync()
            : Task.CompletedTask;

    // A later grant may allow a previously withdrawn source again. Only a new user request may reopen it.
    private Task RestrictRecoveryAsync(MediaSessionGrantResponse grant) =>
        Video?.RestrictRecoveryAsync(grant.AllowedPublishSources,
            grant.QualityPolicy?.MaximumScreenSharePreset) ?? Task.CompletedTask;

    /// <summary>A fresh admission must authorize the retained screen's exact quality before capture resumes.</summary>
    private async Task<MediaSessionGrantResponse> RestoreScreenGrantAsync(MediaSessionGrantResponse grant,
        CancellationToken cancellationToken)
    {
        if (Video?.RequestedScreenQuality is not { } quality || _entry is not { } entry ||
            grant.ScreenShareStopReason is not null || grant.AuthorizedScreenShareQuality is not null ||
            grant.PublishSources.Contains("screen_share", StringComparer.Ordinal) ||
            !grant.AllowedPublishSources.Contains("screen_share", StringComparer.Ordinal) ||
            grant.QualityPolicy is { } policy && !MediaQualityPolicy.IsWithin(quality, policy.MaximumScreenSharePreset))
            return grant;

        // Voice is already admitted in this channel. An optional screen request must not hold its mute gate.
        lock (_requestSync)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _voice.SetTransitionMuted(_transitionMuteOwners.Count != 0);
        }

        try
        {
            var authorized = await AuthorizedAsync(entry, token =>
                _api.AuthorizeScreenShareAsync(entry.ServerAddress, token, grant.SessionId,
                    new AuthorizeScreenShareRequest(Guid.NewGuid(), quality), cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            if (authorized.AuthorizedScreenShareQuality != quality)
                throw new AppApiException(AppApiError.InvalidResponse);
            AcceptPublicationGrant(authorized, grant);
            cancellationToken.ThrowIfCancellationRequested();
            return authorized;
        }
        catch (AppApiException error) when (error.ServerCode is ApiErrorCodes.Forbidden or "MediaQualityExceeded"
                                                or "MediaSessionConflict" or "InternalError" ||
                                            error.Code is AppApiError.Unreachable or AppApiError.Timeout
                                                or AppApiError.InvalidResponse || error.StatusCode >= 500)
        {
            // A declined or unanswered optional request cannot authorize capture or take down voice.
            ClientFailureDiagnostics.Record(error, "Media.ScreenRecovery", stage: "Authorize",
                instanceId: CurrentVoice?.Server.InstanceId, channelId: grant.ChannelId, sessionId: grant.SessionId);
            return grant;
        }
    }

    private async Task RetireLocalMediaForReconnectAsync(bool clearVideoSelection)
    {
        _voice.StopComfortNoise();
        if (Video is not null)
        {
            // Stop consumers before clearing selection. Their RTC room may already be closed.
            await Video.PrepareReconnectAsync().ConfigureAwait(false);
            if (clearVideoSelection) await Video.SelectVideoStreamAsync(null).ConfigureAwait(false);
        }

        await _voice.StopAsync().ConfigureAwait(false);
        await _session.DisconnectAsync().ConfigureAwait(false);
    }

    public async Task<VoiceDevices> GetDevicesAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        var inputs = Task.Run(() => _devices.GetInputDevicesAsync(cancellationToken), cancellationToken);
        var outputs = Task.Run(() => _devices.GetOutputDevicesAsync(cancellationToken), cancellationToken);
        await Task.WhenAll(inputs, outputs).ConfigureAwait(false);
        return new VoiceDevices(await inputs.ConfigureAwait(false), await outputs.ConfigureAwait(false));
    }

    public Task SwitchDevicesAsync(string microphoneId, string? outputId,
        CancellationToken cancellationToken = default) =>
        SwitchDevicesAsync(microphoneId, outputId, false, cancellationToken);

    public Task SwitchDevicesAsync(string microphoneId, string? outputId,
        bool refreshDefaultMicrophone, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(microphoneId);
        return SwitchDevicesCoreAsync(microphoneId, true, outputId, refreshDefaultMicrophone, cancellationToken);
    }

    public Task SwitchMicrophoneAsync(string microphoneId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(microphoneId);
        return SwitchDevicesCoreAsync(microphoneId, false, null, false, cancellationToken);
    }

    public Task SwitchOutputDeviceAsync(string? outputId, CancellationToken cancellationToken = default)
    {
        return SwitchDevicesCoreAsync(null, true, outputId, false, cancellationToken);
    }

    private async Task SwitchDevicesCoreAsync(string? microphoneId, bool updateOutput, string? outputId,
        bool refreshDefaultMicrophone, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (updateOutput)
            lock (_requestSync)
            {
                _pendingOutputSelections++;
                _outputRetryCancellation?.Cancel();
            }

        var entered = false;
        try
        {
            await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
            entered = true;
            if (microphoneId is not null)
            {
                _microphoneId = microphoneId;
                _microphoneDeviceFailed = true;
                if (_grant is not null || _directCall is not null)
                    await _voice.SwitchMicrophoneAsync(microphoneId, refreshDefaultMicrophone, cancellationToken)
                        .ConfigureAwait(false);
                _microphoneDeviceFailed = false;
            }

            if (updateOutput)
            {
                var previousRequest = _requestedOutputId;
                var previousFailure = _outputDeviceFailed;
                _requestedOutputId = outputId;
                _outputDeviceFailed = true;
                try
                {
                    await SwitchOutputCoreAsync(outputId, cancellationToken).ConfigureAwait(false);
                    _outputDeviceFailed = false;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The canceled selection does not replace the previous pending choice.
                    _requestedOutputId = previousRequest;
                    _outputDeviceFailed = previousFailure;
                    throw;
                }
            }

            if (_grant is not null || _directCall is not null)
            {
                ErrorCode = AudioDeviceError;
                PublishChanged();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (entered && ErrorCode is ("AudioDeviceUnavailable" or "MicrophoneUnavailable"))
            {
                ErrorCode = AudioDeviceError;
                PublishChanged();
            }
            throw;
        }
        catch (Exception error)
        {
            ErrorCode = "AudioDeviceUnavailable";
            PublishChanged();
            ClientFailureDiagnostics.Record(error, "Media.AudioDeviceSwitch", ClientFailureLevel.Error,
                stage: microphoneId is not null && updateOutput ? "InputAndOutput" :
                    microphoneId is not null ? "Input" : "Output",
                failureCode: ErrorCode, instanceId: CurrentVoice?.Server.InstanceId,
                channelId: CurrentVoice?.ChannelId, sessionId: CurrentVoice?.SessionId);
            throw;
        }
        finally
        {
            if (entered) _operations.Release();
            if (updateOutput)
                lock (_requestSync) _pendingOutputSelections--;
        }
    }

    /// <summary>Retries the last selected output without interrupting an authorized media session.</summary>
    private async Task RetryOutputDeviceAsync(CancellationToken cancellationToken)
    {
        if (!_outputDeviceFailed || !_voice.IsStarted || _session.State != MediaConnectionState.Connected ||
            _grant is null && _directCall is null || Video?.IsScreenAudioPublishing == true) return;
        CancellationTokenSource retrySource;
        lock (_requestSync)
        {
            // An explicit choice takes priority over an automatic retry. Do not disrupt
            // a running private call's teardown or the user's active screen audio.
            if (_pendingOutputSelections != 0) return;
            if (_directCall is not null)
            {
                if (_directCallCommands is not { IsCancellationRequested: false } commands) return;
                retrySource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, commands.Token);
            }
            else retrySource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _outputRetryCancellation = retrySource;
        }

        using var retry = retrySource;

        try
        {
            await SwitchOutputCoreAsync(_requestedOutputId, retry.Token).ConfigureAwait(false);
            _outputDeviceFailed = false;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // The device may still be unavailable or a newer selection may have canceled the retry.
            return;
        }
        finally
        {
            lock (_requestSync)
                if (ReferenceEquals(_outputRetryCancellation, retry)) _outputRetryCancellation = null;
        }

        if (ErrorCode is "AudioDeviceUnavailable" or "MicrophoneUnavailable")
        {
            ErrorCode = AudioDeviceError;
            PublishChanged();
        }
    }

    private async Task SwitchOutputCoreAsync(string? outputId, CancellationToken cancellationToken)
    {
        var video = _grant is null && _directCall is null ? null : Video;
        try
        {
            if (video is not null)
                await video.UpdateConversationOutputAsync(outputId, cancellationToken).ConfigureAwait(false);
            await _voice.SwitchOutputDeviceAsync(outputId, cancellationToken).ConfigureAwait(false);
            _outputId = outputId;
        }
        catch
        {
            // A failed native switch has no reliable new output. Close sound capture before accepting another source.
            if (video is null) throw;

            try
            {
                await video.SetScreenAudioEnabledAsync(false, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Debug.WriteLine(
                    $"Failed to stop screen audio after device switch failure: {error}");
                ClientFailureDiagnostics.Record(error, "Media.ScreenAudioCleanup",
                    stage: "DisableAfterOutputSwitchFailure", instanceId: CurrentVoice?.Server.InstanceId,
                    channelId: CurrentVoice?.ChannelId, sessionId: CurrentVoice?.SessionId);
            }

            try
            {
                await video.UpdateConversationOutputAsync(_outputId, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                Debug.WriteLine($"Failed to restore conversation output: {error}");
                ClientFailureDiagnostics.Record(error, "Media.AudioOutputRecovery", ClientFailureLevel.Error,
                    stage: "RestorePreviousOutput", instanceId: CurrentVoice?.Server.InstanceId,
                    channelId: CurrentVoice?.ChannelId, sessionId: CurrentVoice?.SessionId);
            }

            throw;
        }
    }

    public void SetMuted(bool value)
    {
        var changed = IsMuted != value;
        IsMuted = value;
        _voice.SetMuted(value);
        if (changed && CanSoundOwnVoiceAction && !IsDeafened &&
            (value || (CanPublishMicrophone && _voice.IsMicrophoneGateOpen)))
            SoundRequested?.Invoke(value ? AppSound.MicOff : AppSound.MicOn);
        PublishChanged();
    }

    public void SetDeafened(bool value)
    {
        var changed = IsDeafened != value;
        IsDeafened = value;
        _voice.SetDeafened(value);
        if (changed && CanSoundOwnVoiceAction)
            SoundRequested?.Invoke(value ? AppSound.DeafenOn : AppSound.DeafenOff);
        PublishChanged();
        if (changed && CurrentVoice is { IsAfk: false } && Volatile.Read(ref _disposed) == 0)
            _ = ObserveSynchronizeAsync();
    }

    public void SetPushToTalkEnabled(bool value)
    {
        IsPushToTalkEnabled = value;
        IsPushToTalkPressed = false;
        _voice.SetPushToTalkEnabled(value);
        PublishChanged();
    }

    public void SetPushToTalkPressed(bool value)
    {
        if (IsPushToTalkPressed == value) return;
        var wasTransmitting = _voice.IsMicrophoneGateOpen;
        IsPushToTalkPressed = value;
        _voice.SetPushToTalkPressed(value);
        if (CanSoundOwnVoiceAction && IsPushToTalkEnabled &&
            (value ? _voice.IsMicrophoneGateOpen : wasTransmitting))
            SoundRequested?.Invoke(value ? AppSound.PttActivate : AppSound.PttDeactivate);
        PublishChanged();
    }

    public void SetPushToTalkLatch(IPushToTalkLatch latch) => _voice.SetPushToTalkLatch(latch);

    public void SetMicrophoneGain(float gain)
    {
        _voice.SetMicrophoneGain(gain);
    }

    public void SetMicrophoneActivation(MicrophoneActivationSettings settings)
    {
        _voice.SetMicrophoneActivation(settings);
    }

    public void SetDpdfNetEnabled(bool enabled)
    {
        _voice.SetDpdfNetEnabled(enabled);
    }

    public void SetDpdfNetAttenuationLimit(double decibels)
    {
        _voice.SetDpdfNetAttenuationLimit(decibels);
    }

    public void SetWebRtcSettings(WebRtcProcessingSettings settings)
    {
        _voice.SetWebRtcSettings(settings);
    }

    public void SetMicrophoneTestMuted(bool muted)
    {
        _voice.SetMicrophoneTestMuted(muted);
    }

    public void SetOutputGain(float gain)
    {
        _voice.SetOutputGain(gain);
    }

    public void SetComfortNoiseGain(float gain)
    {
        _voice.SetComfortNoiseGain(gain);
    }

    public Task<VideoSources> GetVideoSourcesAsync(string? screenSourceId = null,
        IReadOnlyList<CaptureSource>? knownCameras = null, CancellationToken cancellationToken = default)
    {
        return RequireVideo().GetSourcesAsync(screenSourceId, knownCameras, cancellationToken);
    }

    public Task<IReadOnlyList<CaptureSource>> GetScreenAudioSourcesAsync(string? screenSourceId,
        CancellationToken cancellationToken = default)
    {
        return RequireVideo().GetScreenAudioSourcesAsync(screenSourceId, cancellationToken);
    }

    public Task StartCameraAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        return VideoCommandAsync((video, token) => video.StartCameraAsync(sourceId, token), cancellationToken);
    }

    public Task StopCameraAsync(CancellationToken cancellationToken = default)
    {
        return VideoCommandAsync((video, token) => video.StopCameraAsync(token), cancellationToken);
    }

    public Task StartScreenAsync(string sourceId, string? audioSourceId = null,
        CancellationToken cancellationToken = default)
    {
        var preset = QualityPolicy is { } policy &&
                     (int)policy.MaximumScreenSharePreset < (int)ScreenSharePreset.P1080p30
            ? policy.MaximumScreenSharePreset
            : ScreenSharePreset.P1080p30;
        return StartScreenAsync(sourceId, MediaQualityPolicy.GetPreset(preset).Quality, audioSourceId,
            cancellationToken: cancellationToken);
    }

    public Task<ScreenEncoderCapabilities> GetScreenEncoderCapabilitiesAsync() =>
        _session is IMediaScreenEncoderCapabilities capabilities
            ? capabilities.GetScreenEncoderCapabilitiesAsync()
            : Task.FromResult(default(ScreenEncoderCapabilities));

    /// <summary>Obtains server publication admission for the exact profile before opening capture or publishing frames.</summary>
    public Task StartScreenAsync(string sourceId, ScreenShareQualityDto quality, string? audioSourceId = null,
        MediaVideoCodec codec = MediaVideoCodec.Av1, CancellationToken cancellationToken = default)
    {
        return VideoCommandAsync(async (video, commandToken) =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(sourceId);
            ArgumentNullException.ThrowIfNull(quality);
            if (!Enum.IsDefined(codec)) throw new ArgumentOutOfRangeException(nameof(codec));
            if (!CanPublishScreen) throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.Forbidden);
            if (!MediaQualityPolicy.IsValid(quality) || QualityPolicy is { } policy &&
                !MediaQualityPolicy.IsWithin(quality, policy.MaximumScreenSharePreset))
                throw new ArgumentOutOfRangeException(nameof(quality), "Screen quality exceeds the server limit.");
            if (_directCall is not null)
            {
                await video.StartScreenAsync(sourceId, audioSourceId, quality, codec, commandToken).ConfigureAwait(false);
                PublishChanged();
                return;
            }

            var entry = _entry!;
            var previous = _grant!;

            MediaSessionGrantResponse grant;
            try
            {
                grant = await AuthorizeAsync().ConfigureAwait(false);
            }
            catch (AppApiException error) when (error.ServerCode == "MediaSessionConflict" && !video.IsScreenPublishing)
            {
                // A lost start response or stop request can leave a stale quality reservation.
                // VideoCommandAsync still owns this admission. Release it once before retrying.
                await StopScreenAdmissionCoreAsync(previous.SessionId, commandToken).ConfigureAwait(false);
                grant = await AuthorizeAsync().ConfigureAwait(false);
            }
            AcceptPublicationGrant(grant, previous);
            try
            {
                commandToken.ThrowIfCancellationRequested();
                lock (_requestSync)
                {
                    if (_closeRequested || _pendingJoin is not null)
                        throw new OperationCanceledException("The media admission is closing.", commandToken);
                }

                await video.UpdatePermissionsAsync(grant.PublishSources, commandToken).ConfigureAwait(false);
                await video.StartScreenAsync(sourceId, audioSourceId, quality, codec, commandToken)
                    .ConfigureAwait(false);
                PublishChanged();
            }
            catch
            {
                // A failed or cancelled capture must not retain server publication admission.
                try
                {
                    await video.StopScreenAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    ClientFailureDiagnostics.Record(error, "Media.ScreenCleanup",
                        stage: "StopAfterStartFailure", instanceId: CurrentVoice?.Server.InstanceId,
                        channelId: CurrentVoice?.ChannelId, sessionId: CurrentVoice?.SessionId);
                }

                try
                {
                    await StopScreenAdmissionCoreAsync(previous.SessionId, CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    ErrorCode = MediaJoinFailure.GetCode(error);
                    PublishChanged();
                }

                throw;
            }

            return;

            Task<MediaSessionGrantResponse> AuthorizeAsync() => AuthorizedAsync(entry, token =>
                _api.AuthorizeScreenShareAsync(entry.ServerAddress, token, previous.SessionId,
                    new AuthorizeScreenShareRequest(Guid.NewGuid(), quality), commandToken), commandToken);
        }, cancellationToken);
    }

    public async Task StopScreenAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var stop = Video?.SuspendScreenRecovery();
        await VideoCommandAsync(async (video, commandToken) =>
        {
            await video.StopScreenAsync(commandToken).ConfigureAwait(false);
            if (_grant is { } grant)
                await StopScreenAdmissionCoreAsync(grant.SessionId, commandToken).ConfigureAwait(false);
            PublishChanged();
        }, cancellationToken, stop).ConfigureAwait(false);
    }

    private async Task StopScreenAdmissionCoreAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var entry = _entry!;
        var previous = _grant!;
        var grant = await AuthorizedAsync(entry, token => _api.StopScreenShareAsync(entry.ServerAddress, token,
                sessionId, new StopScreenShareRequest(Guid.NewGuid()), cancellationToken), cancellationToken)
            .ConfigureAwait(false);
        AcceptPublicationGrant(grant, previous);
        await RequireVideo().UpdatePermissionsAsync(grant.PublishSources, cancellationToken).ConfigureAwait(false);
    }

    private static MediaGrantIdentity GrantIdentity(MediaSessionGrantResponse grant) =>
        new(grant.SessionId, grant.RoomId, grant.RoomName);

    private void AcceptPublicationGrant(MediaSessionGrantResponse grant, MediaSessionGrantResponse previous)
    {
        if (GrantIdentity(grant) != GrantIdentity(previous) ||
            grant.ChannelId != previous.ChannelId || grant.Identity != previous.Identity)
            throw new AppApiException(AppApiError.InvalidResponse);
        _grant = grant;
    }

    public Task StartScreenAudioAsync(string audioSourceId, CancellationToken cancellationToken = default)
    {
        return VideoCommandAsync((video, token) => video.StartScreenAudioAsync(audioSourceId, token),
            cancellationToken);
    }

    public Task SetScreenAudioEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        return VideoCommandAsync((video, token) => video.SetScreenAudioEnabledAsync(enabled, token),
            cancellationToken);
    }

    public Task SelectScreenAsync(string? participantIdentity, CancellationToken cancellationToken = default)
    {
        return VideoCommandAsync((video, token) => video.SelectScreenAsync(participantIdentity, token),
            cancellationToken);
    }

    public async Task SelectVideoStreamAsync(string? trackId, CancellationToken cancellationToken = default)
    {
        if (trackId is not null)
        {
            await VideoCommandAsync((video, token) => video.SelectVideoStreamAsync(trackId, token),
                cancellationToken).ConfigureAwait(false);
            return;
        }

        // Closing the viewer applies to the global UI intent, including a room being reauthorized.
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await RequireVideo().SelectVideoStreamAsync(null, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operations.Release();
        }
    }

    public async Task SetVideoCatalogVisibleAsync(bool visible, CancellationToken cancellationToken = default)
    {
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await RequireVideo().SetVideoCatalogVisibleAsync(visible, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operations.Release();
        }
    }

    public Task SetVisibleThumbnailTracksAsync(string[] tracks, CancellationToken cancellationToken = default)
    {
        return VideoCommandAsync((video, token) => video.SetVisibleThumbnailTracksAsync(tracks, token), cancellationToken);
    }

    /// <summary>Enables or disables low-resolution screen-share snapshots for the active voice room.</summary>
    public async Task SetVoiceRoomPreviewsVisibleAsync(bool visible, CancellationToken cancellationToken = default)
    {
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await RequireVideo().SetVoiceRoomPreviewsVisibleAsync(visible, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operations.Release();
        }
    }

    public async Task SetVideoReceptionEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await RequireVideo().SetVideoReceptionEnabledAsync(enabled, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operations.Release();
        }
    }

    public async Task SetVideoDisplaySizeAsync(MediaVideoDisplaySize? size,
        CancellationToken cancellationToken = default)
    {
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            await RequireVideo().SetVideoDisplaySizeAsync(size, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operations.Release();
        }
    }

    public void SetScreenAudioMuted(bool muted)
    {
        RequireVideo().SetScreenAudioMuted(muted);
    }

    public void SetScreenAudioGain(float gain)
    {
        RequireVideo().SetScreenAudioGain(gain);
    }

    public void SetScreenPlaybackGain(float gain)
    {
        RequireVideo().SetScreenPlaybackGain(gain);
    }

    private VideoMediaCoordinator RequireVideo()
    {
        return Video ?? throw new InvalidOperationException("Video media is not configured.");
    }

    private async Task VideoCommandAsync(Func<VideoMediaCoordinator, CancellationToken, Task> command,
        CancellationToken cancellationToken, VideoMediaCoordinator.ScreenRecoverySuspension? stop = null)
    {
        ThrowIfDisposed();
        var expected = PlaybackSession ?? throw new InvalidOperationException("Connect to a media session first.");
        var expectedEntry = _entry;
        await _operations.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (!ReferenceEquals(_entry, expectedEntry) || PlaybackSession is not { } current ||
                current.Server != expected.Server || current.ChannelId != expected.ChannelId ||
                (current.SessionId != expected.SessionId || current.RoomId != expected.RoomId) && stop?.IsCurrent != true)
                throw new OperationCanceledException("The media admission changed before this command ran.",
                    cancellationToken);
            lock (_requestSync)
            {
                if (_closeRequested || (_pendingJoin is not null && _directCall is null))
                    throw new OperationCanceledException("The media admission is closing.", cancellationToken);
            }

            using var callCommands = _directCallCommands is { } commands
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, commands.Token) : null;
            var token = callCommands?.Token ?? cancellationToken;
            token.ThrowIfCancellationRequested();
            await command(RequireVideo(), token).ConfigureAwait(false);
        }
        finally
        {
            _operations.Release();
        }
    }

    public void SetParticipantVolume(Guid userId, float volume)
    {
        if (userId == Guid.Empty) throw new ArgumentException("Participant is required.", nameof(userId));
        if (!ParticipantPlaybackGain.IsValid(volume)) throw new ArgumentOutOfRangeException(nameof(volume));
        if (CurrentVoice is not { } current) return;
        lock (_settingsSync)
        {
            _volumes[(current.Server, userId)] = volume;
        }

        foreach (var participant in Participants.Where(item => item.UserId == userId))
            _voice.SetParticipantGain(participant.Identity, volume);
    }

    public float GetParticipantVolume(Guid userId)
    {
        if (CurrentVoice is not { } current) return 1f;
        lock (_settingsSync)
        {
            return _volumes.GetValueOrDefault((current.Server, userId), 1f);
        }
    }

    /// <summary>Reads requested participant levels with one pass over the current room snapshot and audio tracks.</summary>
    public IReadOnlyDictionary<Guid, float> GetParticipantMicrophoneLevels()
    {
        var result = new Dictionary<Guid, float>();
        if (CurrentVoice is null || _entry is not { } entry) return result;

        var remoteLevels = _voice.GetParticipantMicrophoneLevels();
        foreach (var participant in Participants)
        {
            var level = remoteLevels.GetValueOrDefault(participant.Identity);
            result[participant.UserId] = Math.Max(result.GetValueOrDefault(participant.UserId), level);
        }

        result[entry.UserId] = _voice.MicrophoneLevel;
        return result;
    }

    /// <summary>Reports microphone speech even before a media identity appears in the server participant snapshot.</summary>
    public bool HasSpeakingParticipants
    {
        get
        {
            lock (_speakingSync) return _speakingByIdentity.Count > 0;
        }
    }

    public bool IsParticipantSpeaking(Guid userId)
    {
        if (CurrentVoice is null || _entry is not { } entry) return false;
        var participants = Participants;
        lock (_speakingSync)
        {
            if (userId == entry.UserId && _speakingByIdentity.Contains(string.Empty)) return true;
            return participants.Any(participant =>
                participant.UserId == userId && _speakingByIdentity.Contains(participant.Identity));
        }
    }

    /// <summary>Starts the requested output when possible, retaining the previous route as a fallback.</summary>
    private async Task StartVoiceWithSelectedOutputAsync(bool publishMicrophone, MediaJoinProgress progress,
        CancellationToken cancellationToken)
    {
        var output = _outputId;
        CancellationTokenSource? retrySource = null;
        CancellationToken callToken = default;
        lock (_requestSync)
        {
            if (_outputDeviceFailed && _pendingOutputSelections == 0 &&
                !string.Equals(_requestedOutputId, _outputId, StringComparison.Ordinal))
            {
                if (_directCall is not null && _directCallCommands is not { IsCancellationRequested: false })
                    throw new OperationCanceledException("The direct call is ending.");
                callToken = _directCall is null ? CancellationToken.None :
                    _directCallCommands?.Token ?? new CancellationToken(true);
                retrySource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, callToken);
                _outputRetryCancellation = retrySource;
                output = _requestedOutputId;
            }
        }

        using var retry = retrySource;
        try
        {
            try
            {
                await _voice.StartAsync(_microphoneId, output, publishMicrophone, progress,
                    retry?.Token ?? cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (retry is not null && !cancellationToken.IsCancellationRequested &&
                                          !callToken.IsCancellationRequested &&
                                          (error is OperationCanceledException
                                              ? retry.IsCancellationRequested
                                              : progress.Stage == MediaJoinStage.AudioOutput))
            {
                // A failed or superseded retry leaves the previous route available.
                await _voice.StartAsync(_microphoneId, _outputId, publishMicrophone, progress, cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            _outputId = output;
            if (string.Equals(output, _requestedOutputId, StringComparison.Ordinal)) _outputDeviceFailed = false;
        }
        finally
        {
            if (retry is not null)
                lock (_requestSync)
                    if (ReferenceEquals(_outputRetryCancellation, retry)) _outputRetryCancellation = null;
        }
    }

    /// <summary>Returns false when synchronization must recheck membership before one full retry.</summary>
    private async Task<bool> TryConnectGrantCoreAsync(MediaSessionGrantResponse grant, bool fastRecovery,
        MediaJoinProgress progress, CancellationToken cancellationToken, bool synchronizing = false,
        IPreparedMediaRoom? preparedRoom = null)
    {
        _voice.SetTransitionMuted(true);
        var mediaStarted = false;
        try
        {
            Interlocked.Exchange(ref _playbackStateInvalidated, 1);
            lock (_speakingSync)
            {
                _speakingByIdentity.Clear();
            }

            RemoteSpeechChanged?.Invoke();
            SetPushToTalkPressed(false);
            progress.Stage = MediaJoinStage.Admission;
            await RestrictRecoveryAsync(grant).ConfigureAwait(false);
            using var deadline = fastRecovery
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : null;
            var started = Stopwatch.GetTimestamp();
            try
            {
                progress.Stage = MediaJoinStage.Transport;
                deadline?.CancelAfter(FirstRecoveryTimeout);
                var mediaEntry = _entry ?? throw new InvalidOperationException("A server context is required.");
                if (preparedRoom is not null)
                    await preparedRoom.ActivateAsync(cancellationToken).ConfigureAwait(false);
                else
                    await _session.ConnectAsync(new Uri(grant.ServerUrl), grant.Token, mediaEntry.InstanceId,
                        mediaEntry.Context.ServerIdentityKey ?? throw new InvalidOperationException("A trusted server identity is required."),
                        mediaEntry.ServerAddress, deadline?.Token ?? cancellationToken)
                        .ConfigureAwait(false);
            }
            catch (Exception error) when (deadline is not null && !cancellationToken.IsCancellationRequested &&
                                          (error is IOException or TimeoutException ||
                                           error is OperationCanceledException && deadline.IsCancellationRequested))
            {
                ClientFailureDiagnostics.Record(error, "Media.Synchronization",
                    stage: "FirstReconnect", instanceId: CurrentVoice?.Server.InstanceId, channelId: grant.ChannelId,
                    sessionId: grant.SessionId, failureCode: error is IOException ? "TransportError" : "ConnectTimeout",
                    durationMilliseconds: Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return false;
            }
            catch (Exception error) when (error is not OperationCanceledException &&
                                          !cancellationToken.IsCancellationRequested &&
                                          GrantExpired() && _entry is not null)
            {
                var entry = _entry;
                await _session.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
                // An expiring reconnect can coincide with a moderator move or another device taking over.
                // Reuse the bounded status loop so it can also handle silent placement and normal departure.
                if (synchronizing) return false;
                progress.Stage = MediaJoinStage.Admission;
                var token = _voiceAccessToken!;
                RequireSameLogin(entry, token);
                var status = await _api.GetMediaSessionStatusAsync(entry.ServerAddress, token, grant.SessionId,
                    cancellationToken).ConfigureAwait(false);
                var disposition = MediaSessionPolicy.AssessStatus(grant.ChannelId, status);
                if (disposition == MediaSessionDisposition.Invalid)
                    throw new AppApiException(AppApiError.InvalidResponse);
                if (disposition == MediaSessionDisposition.Denied || status.AfkPlacement is not null ||
                    status.MovedToChannelId is not null)
                    throw new AppApiException(AppApiError.RequestFailed, status.RevocationReason ?? "MediaSessionRevoked");
                grant = await EnterAfterStatusAsync(entry, token, grant, status).ConfigureAwait(false) ??
                        throw new AppApiException(AppApiError.RequestFailed, "MediaSessionConflict");
                _grant = grant;
                cancellationToken.ThrowIfCancellationRequested();
                if (CurrentVoice is { } current)
                    CurrentVoice = current with { SessionId = grant.SessionId, RoomId = grant.RoomId };
                await RestrictRecoveryAsync(grant).ConfigureAwait(false);
                progress.Stage = MediaJoinStage.Transport;
                await _session.ConnectAsync(new Uri(grant.ServerUrl), grant.Token, entry.InstanceId,
                    entry.Context.ServerIdentityKey ?? throw new InvalidOperationException("A trusted server identity is required."),
                    entry.ServerAddress, cancellationToken)
                    .ConfigureAwait(false);
            }

            RequireSameLogin(_entry!, _voiceAccessToken!);
            progress.Stage = MediaJoinStage.Audio;
            await _voice.SetMicrophoneBitrateAsync(grant.MicrophoneBitrateKbps, cancellationToken)
                .ConfigureAwait(false);
            _otherAudioWorkerFailed = false;
            await StartVoiceWithSelectedOutputAsync(
                grant.PublishSources.Contains("microphone", StringComparer.Ordinal), progress, cancellationToken)
                .ConfigureAwait(false);
            if (Video is not null)
            {
                progress.Stage = MediaJoinStage.Video;
                // Establish voice on the final admission before the optional screen request.
                var updated = await RestoreScreenGrantAsync(grant, cancellationToken).ConfigureAwait(false);
                if (!ReferenceEquals(updated, grant))
                    await ApplyMicrophoneGrantAsync(updated, cancellationToken).ConfigureAwait(false);
                await Video.StartAsync(updated.PublishSources, _outputId, cancellationToken).ConfigureAwait(false);
            }
            _microphoneDeviceFailed = false;
            mediaStarted = true;
            return true;
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested &&
                                                      _session.State == MediaConnectionState.Disconnected)
        {
            // Closing the transport cancels pending publications even when the user still wants to join.
            progress.Stage = MediaJoinStage.Transport;
            throw new IOException("The media connection closed during room startup.", error);
        }
        finally
        {
            if (mediaStarted)
                lock (_requestSync)
                    _voice.SetTransitionMuted(_transitionMuteOwners.Count != 0);
        }
    }

    private async Task RefreshPresenceCoreAsync(CancellationToken cancellationToken)
    {
        if (_entry is not { } entry || CurrentVoice is not { } voice) return;
        var previousLive = Volatile.Read(ref _livePresence);
        VoiceChannelStateResponse response;
        try
        {
            response = await AuthorizedAsync(entry, token =>
                    _api.GetVoiceChannelStateAsync(entry.ServerAddress, token, voice.ChannelId, cancellationToken),
                cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AppApiException error) when (error.Code is AppApiError.Unreachable or AppApiError.Timeout)
        {
            ErrorCode = MediaJoinFailure.GetCode(error, MediaJoinStage.Presence);
            return;
        }
        ApplyPresenceSnapshot(voice, previousLive, response);
    }

    private void ApplyPresenceSnapshot(CurrentVoiceSession voice, LiveVoicePresence? previousLive,
        VoiceChannelStateResponse response)
    {
        if (CurrentVoice != voice || _entry?.Key != voice.Server) return;
        if (response.ChannelId == voice.ChannelId && (response.RoomId is null || response.RoomId == voice.RoomId))
        {
            var latestLive = Volatile.Read(ref _livePresence);
            var scopedLive = latestLive?.Server == voice.Server ? latestLive : null;
            var liveChangedDuringRequest = scopedLive is not null && !ReferenceEquals(previousLive, scopedLive);
            // A transport epoch accepted while this request was in flight is newer than its response.
            if (!(liveChangedDuringRequest && scopedLive!.Snapshot.Epoch != response.Epoch))
            {
                VoiceState = response;
                // A pre-existing snapshot from another epoch is obsolete once HTTP establishes the baseline.
                if (scopedLive is not null && scopedLive.Snapshot.Epoch != response.Epoch &&
                    !liveChangedDuringRequest)
                    Interlocked.CompareExchange(ref _livePresence, null, scopedLive);
            }
        }

        if (!voice.IsAfk && VoiceState is not null &&
            Participants.FirstOrDefault(participant => participant.SessionId == voice.SessionId) is { } self)
        {
            var desiredScreen = WatchingScreenIdentity;
            if (self.WatchingScreenIdentity != desiredScreen && (desiredScreen is null ||
                                                                 Participants.Any(participant =>
                                                                     participant.Identity == desiredScreen &&
                                                                     participant.PublishedSources?.Contains(
                                                                         "screen_share", StringComparer.Ordinal) ==
                                                                     true)))
            {
                Interlocked.Exchange(ref _playbackStateInvalidated, 1);
            }
        }

        if (!voice.IsAfk) ScheduleOutputStateReport();

        lock (_settingsSync)
        {
            foreach (var participant in Participants)
                if (_volumes.TryGetValue((voice.Server, participant.UserId), out var volume))
                    _voice.SetParticipantGain(participant.Identity, volume);
        }
    }

    private bool GrantExpired()
    {
        return _entry is { } entry && _grant is { } grant &&
               SessionLifetimePolicy.IsExpired(grant.ExpiresAt,
                   (_api as IServerClock)?.GetServerUtcNow(entry.ServerAddress));
    }

    private static Task<T> AuthorizedAsync<T>(ServerContextEntry entry, Func<string, Task<T>> action,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return action(AccessToken(entry));
    }

    private bool OwnsVoice(ServerContextEntry entry) =>
        entry.IsEnabled && _voiceAccessToken is { } token && entry.Context.SessionToken == token;

    private static void RequireSameLogin(ServerContextEntry entry, string token)
    {
        if (!entry.IsEnabled || entry.Context.SessionToken != token)
            throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.SessionRevoked);
    }

    private static string AccessToken(ServerContextEntry entry)
    {
        return entry.Context.SessionToken ??
               throw new AppApiException(AppApiError.RequestFailed,
                   ApiErrorCodes.SessionRevoked);
    }

    private async Task EndDeniedCoreAsync(string error)
    {
        _changingRoom = true;
        await CloseCurrentCoreAsync().ConfigureAwait(false);
        State = GlobalMediaState.Failed;
        ErrorCode = error;
        PublishChanged();
    }

    /// <summary>Retires local owners before bounded server cleanup and returns its safe diagnostic.</summary>
    private async Task<string?> CloseCurrentCoreAsync(bool leaveServer = true)
    {
        _voice.StopComfortNoise();
        string? cleanupError = null;
        var directCall = _directCall is not null;
        var sessionId = _grant?.SessionId ?? CurrentVoice?.SessionId;
        var entry = _entry;
        var token = _voiceAccessToken;
        _voiceAccessToken = null;
        _grant = null;
        _entry = null;
        CurrentVoice = null;
        lock (_requestSync)
        {
            _directCall = null;
            _directCallCommands?.Cancel();
            _directCallCommands?.Dispose();
            _directCallCommands = null;
        }
        VoiceState = null;
        Volatile.Write(ref _livePresence, null);
        lock (_speakingSync)
        {
            _speakingByIdentity.Clear();
        }

        RemoteSpeechChanged?.Invoke();
        if (entry is not null) entry.PropertyChanged -= OnContextChanged;
        _activity.SetContinuousActivity("voice-speech", false);
        SetPushToTalkPressed(false);
        // A closed direct transport cancels publication acknowledgements while ICE is unavailable.
        if (directCall) await DisconnectTransportAsync().ConfigureAwait(false);
        // Local capture cleanup precedes application API cleanup even when either transport is offline.
        if (Video is not null)
            try
            {
                await Video.StopAsync().ConfigureAwait(false);
            }
            catch
            {
                cleanupError = "MediaCleanupFailed";
            }

        try
        {
            await _voice.StopAsync().ConfigureAwait(false);
        }
        catch
        {
            cleanupError = "MediaCleanupFailed";
        }

        if (!directCall) await DisconnectTransportAsync().ConfigureAwait(false);

        if (!leaveServer || sessionId is not { } id || entry is null || token is null)
            return cleanupError;

        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            var leave = _api.LeaveMediaSessionAsync(entry.ServerAddress, token,
                new LeaveMediaSessionRequest(Guid.NewGuid(), id),
                cleanup.Token);
            await leave.WaitAsync(cleanup.Token).ConfigureAwait(false);
        }
        catch
        {
            cleanupError ??= "MediaLeaveUnconfirmed";
        }

        return cleanupError;

        async Task DisconnectTransportAsync()
        {
            try
            {
                await _session.DisconnectAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                cleanupError = "MediaCleanupFailed";
            }
        }
    }

    private async Task LeaveLateAdmissionAsync(ServerContextEntry entry, Guid sessionId, string? token)
    {
        if (sessionId == Guid.Empty || token is null) return;
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await _api.LeaveMediaSessionAsync(entry.ServerAddress, token,
                new LeaveMediaSessionRequest(Guid.NewGuid(), sessionId), cleanup.Token).ConfigureAwait(false);
        }
        catch
        {
            // The admission may already have expired or the caller may be offline; local teardown still proceeds.
        }
    }

    private async Task KeepSynchronizedAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(_refreshInterval);
            while (await timer.WaitForNextTickAsync(_lifetime.Token).ConfigureAwait(false))
                try
                {
                    await SynchronizeAsync(_lifetime.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    /* Safe error state was published; a later timer tick retries independently of chat. */
                }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
    }

    private void OnContextChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_entry is not { } entry || OwnsVoice(entry)) return;
        BeginClosing();
        _ = CloseRevokedContextAsync(entry);
    }

    private async Task CloseRevokedContextAsync(ServerContextEntry entry)
    {
        try
        {
            await _operations.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            try
            {
                if (ReferenceEquals(_entry, entry) && !OwnsVoice(entry))
                    await EndDeniedCoreAsync("SessionRevoked").ConfigureAwait(false);
            }
            finally
            {
                _changingRoom = false;
                _operations.Release();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
    }

    private void OnMediaStateChanged(object? sender, MediaConnectionStateChangedEventArgs args)
    {
        switch (args.State)
        {
            case MediaConnectionState.Reconnecting:
            case MediaConnectionState.Disconnected:
                Interlocked.Exchange(ref _playbackStateInvalidated, 1);
                break;
            case MediaConnectionState.Connected:
                Interlocked.Exchange(ref _disconnectRecoveryStarted, 0);
                break;
            case MediaConnectionState.Connecting:
            default:
                break;
        }
        if (_changingRoom || CurrentVoice is null || Volatile.Read(ref _disposed) != 0) return;
        switch (args.State)
        {
            case MediaConnectionState.Disconnected:
                if (Interlocked.CompareExchange(ref _disconnectRecoveryStarted, 1, 0) == 0)
                    _ = ObserveSynchronizeAsync();
                break;
            case MediaConnectionState.Reconnecting:
                State = GlobalMediaState.Reconnecting;
                PublishChanged();
                break;
            case MediaConnectionState.Connected:
                _ = ObserveSynchronizeAsync();
                break;
            case MediaConnectionState.Connecting:
            default:
                break;
        }
    }

    private void OnMediaDisconnected(object? sender, MediaDisconnectedEventArgs args)
    {
        Interlocked.Exchange(ref _playbackStateInvalidated, 1);
        if (_changingRoom || CurrentVoice is null || Volatile.Read(ref _disposed) != 0) return;
        State = GlobalMediaState.Reconnecting;
        PublishChanged();
        if (_session.State != MediaConnectionState.Disconnected ||
            Interlocked.CompareExchange(ref _disconnectRecoveryStarted, 1, 0) != 0) return;
        _ = ObserveSynchronizeAsync();
    }

    private async Task ObserveSynchronizeAsync((ServerContext Context, Guid SessionId)? moderation = null)
    {
        try
        {
            await SynchronizeAsync(false, _lifetime.Token, moderation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            Debug.WriteLine($"Media synchronization failed after a state change: {error}");
            ClientFailureDiagnostics.Record(error, "Media.Synchronization", ClientFailureLevel.Error,
                stage: "AfterStateChange", instanceId: CurrentVoice?.Server.InstanceId,
                channelId: CurrentVoice?.ChannelId, sessionId: CurrentVoice?.SessionId);
        }
    }

    private void OnWorkerFailed(object? sender, MediaWorkerFailedEventArgs args)
    {
        var microphone = args.Operation.StartsWith("microphone", StringComparison.Ordinal);
        var code = microphone ? "MicrophoneUnavailable" : "AudioDeviceUnavailable";
        ClientFailureDiagnostics.Record(args.Error, "Media.AudioWorker", ClientFailureLevel.Error,
            stage: microphone ? "Microphone" :
                args.Operation.StartsWith("remote audio", StringComparison.Ordinal) ? "RemoteAudio" :
                args.Operation == "render reference" ? "RenderReference" :
                args.Operation == "push-to-talk latch" ? "PushToTalkLatch" : "AudioWorker",
            failureCode: code, instanceId: PlaybackSession?.Server.InstanceId,
            channelId: CurrentVoice?.ChannelId, sessionId: PlaybackSession?.SessionId);
        // The observer releases its capture before raising this event. A refresh may
        // already have replaced the publication or the user may have left the call.
        if (microphone && (!CanPublishMicrophone || _voice.IsMicrophonePublishing)) return;
        var reference = args.Operation == "render reference";
        if (reference && (!CanPublishMicrophone || !_voice.HasPlaybackReferenceFailure)) return;
        if (!microphone && !reference)
        {
            if (args.Operation.StartsWith("remote audio ", StringComparison.Ordinal) &&
                !args.Operation.StartsWith("remote audio cleanup ", StringComparison.Ordinal))
            {
                if (!_voice.HasRemotePlaybackFailure) return;
            }
            else _otherAudioWorkerFailed = true;
        }
        ErrorCode = code;
        PublishChanged();
    }

    private void OnVideoChanged()
    {
        _activity.SetContinuousActivity("voice-camera", Video?.IsCameraPublishing == true);
        _activity.SetContinuousActivity("voice-screen", Video?.IsScreenPublishing == true);
        _activity.SetContinuousActivity("voice-watching", Video?.SelectedVideoTrackId is not null);
        var watching = WatchingScreenIdentity;
        if (Interlocked.Exchange(ref _observedWatchingScreenIdentity, watching) != watching)
        {
            Interlocked.Increment(ref _playbackReportRevision);
            SchedulePlaybackReport();
            ScheduleOutputStateReport();
        }

        PublishChanged();
    }

    private string? WatchingScreenIdentity => _session.State == MediaConnectionState.Connected &&
                                              Video is
                                              {
                                                  SelectedVideoTarget: { Source: MediaTrackSource.Screen } target,
                                                  SelectedVideoTrackId: not null
                                              }
        ? target.ParticipantIdentity
        : null;

    private void SchedulePlaybackReport()
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            Interlocked.CompareExchange(ref _playbackReportPending, 1, 0) != 0) return;
        _ = ReportPlaybackChangesAsync();
    }

    private void ScheduleOutputStateReport()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        Interlocked.Increment(ref _outputReportRevision);
        if (Interlocked.CompareExchange(ref _outputReportPending, 1, 0) != 0) return;
        _ = ReportOutputStateChangesAsync();
    }

    /// <summary>Reports optional viewer feedback outside the roster synchronization owner.</summary>
    private async Task ReportOutputStateChangesAsync()
    {
        long revision = 0;
        try
        {
            do
            {
                revision = Volatile.Read(ref _outputReportRevision);
                await _outputReportOperations.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                try
                {
                    if (_closeRequested || _changingRoom || _entry is not { } entry ||
                        CurrentVoice is not { IsAfk: false } voice || _grant is null ||
                        _grant.SessionId != voice.SessionId) return;

                    if (Interlocked.Exchange(ref _playbackStateInvalidated, 0) != 0)
                        _reportedOutputState = null;
                    var outputState = (voice.SessionId, IsDeafened, WatchingScreenIdentity);
                    var watchedTrackId = Video?.SelectedVideoTrackId;
                    if (_reportedOutputState == outputState) continue;
                    try
                    {
                        await AuthorizedAsync(entry, async token =>
                        {
                            await _api.UpdateVoiceOutputStateAsync(entry.ServerAddress, token, voice.SessionId,
                                    new UpdateVoiceOutputStateRequest(Guid.NewGuid(), outputState.IsDeafened,
                                        outputState.WatchingScreenIdentity), _lifetime.Token)
                                .ConfigureAwait(false);
                            return true;
                        }, _lifetime.Token).ConfigureAwait(false);
                        if (CurrentVoice == voice && _entry?.Key == entry.Key && IsDeafened == outputState.IsDeafened &&
                            WatchingScreenIdentity == outputState.WatchingScreenIdentity)
                        {
                            _reportedOutputState = outputState;
                            _lastOutputReportFailure = null;
                        }
                    }
                    catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        _reportedOutputState = null;
                        if (error is AppApiException
                            { ServerCode: ApiErrorCodes.Forbidden or ApiErrorCodes.WatchTargetUnavailable } &&
                            outputState.WatchingScreenIdentity is { } unavailableIdentity &&
                            watchedTrackId is not null && CurrentVoice == voice &&
                            _grant?.SessionId == voice.SessionId &&
                            Video?.SelectedVideoTrackId == watchedTrackId &&
                            Video?.SelectedVideoTarget is { Source: MediaTrackSource.Screen } selected &&
                            selected.ParticipantIdentity == unavailableIdentity)
                        {
                            try
                            {
                                await Video.ClearVideoSelectionAsync(selected, _lifetime.Token).ConfigureAwait(false);
                                _lastWatchCleanupFailure = null;
                            }
                            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
                            {
                                throw;
                            }
                            catch (Exception cleanupError)
                            {
                                RecordVoiceReportFailure(ref _lastWatchCleanupFailure, cleanupError, voice,
                                    "Media.VoiceOutputReportCleanup", "ClearUnavailableWatchTarget");
                            }
                        }

                        if (error is not AppApiException
                            {
                                ServerCode: ApiErrorCodes.Forbidden or ApiErrorCodes.WatchTargetUnavailable
                            })
                            RecordVoiceReportFailure(ref _lastOutputReportFailure, error, voice,
                                "Media.VoiceOutputStateReport", "UpdateOutputState");
                    }
                }
                finally
                {
                    _outputReportOperations.Release();
                }
            } while (revision != Volatile.Read(ref _outputReportRevision));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            RecordVoiceReportFailure(ref _lastOutputReportFailure, error, CurrentVoice,
                "Media.VoiceOutputStateReport", "Worker");
        }
        finally
        {
            Volatile.Write(ref _outputReportPending, 0);
            if (revision != Volatile.Read(ref _outputReportRevision)) ScheduleOutputStateReport();
        }
    }

    /// <summary>Coalesces viewing changes behind the media owner so late reports cannot update another room.</summary>
    private async Task ReportPlaybackChangesAsync()
    {
        var lifetime = _lifetime.Token;
        long revision = 0;
        CurrentVoiceSession? reportVoice = null;
        try
        {
            do
            {
                revision = Volatile.Read(ref _playbackReportRevision);
                await _operations.WaitAsync(lifetime).ConfigureAwait(false);
                ServerContextEntry entry;
                ServerContext context;
                VoiceChannelStateResponse? baseline;
                LiveVoicePresence? previousLive;
                string accessToken;
                try
                {
                    if (_closeRequested || _changingRoom || _entry is null ||
                        CurrentVoice is not { IsAfk: false } voice || _grant is null) return;
                    reportVoice = voice;
                    entry = _entry;
                    context = entry.Context;
                    accessToken = AccessToken(entry);
                    baseline = VoiceState;
                    previousLive = Volatile.Read(ref _livePresence);
                }
                finally
                {
                    _operations.Release();
                }
                // The viewer must be able to enable reception while the server is reporting presence.
                VoiceChannelStateResponse? snapshot = null;
                AppApiException? reportFailure = null;
                try
                {
                    snapshot = await _api.GetVoiceChannelStateForPlaybackReportAsync(entry.ServerAddress,
                        accessToken, reportVoice.ChannelId, lifetime).ConfigureAwait(false);
                }
                catch (AppApiException error) when (error.Code is AppApiError.Unreachable or AppApiError.Timeout)
                {
                    reportFailure = error;
                }
                await _operations.WaitAsync(lifetime).ConfigureAwait(false);
                try
                {
                    if (CurrentVoice != reportVoice || !ReferenceEquals(_entry, entry) ||
                        !ReferenceEquals(entry.Context, context) || _closeRequested || _changingRoom ||
                        revision != Volatile.Read(ref _playbackReportRevision))
                        continue;
                    if (snapshot is not null && ReferenceEquals(baseline, VoiceState))
                        ApplyPresenceSnapshot(reportVoice, previousLive, snapshot);
                    if (reportFailure is null) _lastPlaybackReportFailure = null;
                    else
                        RecordVoiceReportFailure(ref _lastPlaybackReportFailure, reportFailure, reportVoice,
                            "Media.VoicePlaybackStateReport", "RefreshPresence");
                    PublishChanged();
                }
                finally
                {
                    _operations.Release();
                }
            } while (revision != Volatile.Read(ref _playbackReportRevision));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            // The normal synchronization loop retries a failed report without changing viewer intent.
            RecordVoiceReportFailure(ref _lastPlaybackReportFailure, error, reportVoice,
                "Media.VoicePlaybackStateReport", reportVoice is null ? "Worker" : "RefreshPresence");
        }
        finally
        {
            Volatile.Write(ref _playbackReportPending, 0);
            if (revision != Volatile.Read(ref _playbackReportRevision)) SchedulePlaybackReport();
        }
    }

    private static void RecordVoiceReportFailure(ref VoiceReportFailure? previous, Exception error,
        CurrentVoiceSession? voice, string operation, string stage)
    {
        var apiFailure = error as AppApiException;
        var serverCode = apiFailure is not null && ApiErrorCodes.IsKnown(apiFailure.ServerCode)
            ? apiFailure.ServerCode
            : null;
        var failure = new VoiceReportFailure(error.GetType(), apiFailure?.Code, serverCode,
            apiFailure?.StatusCode, voice?.SessionId, stage);
        if (previous == failure) return;

        previous = failure;
        ClientFailureDiagnostics.Record(error, operation,
            instanceId: voice?.Server.InstanceId, channelId: voice?.ChannelId, sessionId: voice?.SessionId,
            stage: stage, failureCode: serverCode ?? apiFailure?.Code.ToString());
    }

    private readonly record struct VoiceReportFailure(Type ErrorType, AppApiError? ApiError, string? ServerCode,
        int? StatusCode, Guid? SessionId, string Stage);

    private void OnNoiseSuppressionChanged(object? sender, EventArgs args)
    {
        PublishChanged();
    }

    private void OnSpeechActivationChanged(object? sender, EventArgs args)
    {
        PublishChanged();
    }

    private void OnSpeakingChanged(object? sender, ParticipantSpeakingChangedEventArgs args)
    {
        lock (_speakingSync)
        {
            if (CurrentVoice is null || _entry is not { } entry) return;
            // Frame and expiry notifications can race after Voice releases its lock.
            // Read its current state while serializing this cache and its notifications.
            var speaking = _voice.IsParticipantSpeaking(args.ParticipantIdentity);
            if (args.ParticipantIdentity.Length == 0) _activity.SetContinuousActivity("voice-speech", speaking);
            // Media can precede the HTTP participant snapshot. Retain active identities
            // until their silent notification, without requiring a participant row yet.
            if (speaking) _speakingByIdentity.Add(args.ParticipantIdentity);
            else _speakingByIdentity.Remove(args.ParticipantIdentity);
            var userId = args.ParticipantIdentity.Length == 0
                ? entry.UserId
                : Participants.FirstOrDefault(item => item.Identity == args.ParticipantIdentity)?.UserId;
            if (userId is { } id && id != Guid.Empty) SpeakingChanged?.Invoke(new VoiceSpeakingChanged(id, speaking));
        }

        if (args.ParticipantIdentity.Length != 0) RemoteSpeechChanged?.Invoke();
    }

    /// <summary>Cancels only an unfinished join attempt without closing or muting a live session.</summary>
    public void CancelPendingJoin()
    {
        lock (_requestSync)
        {
            _pendingJoin?.Cancel();
        }
    }

    /// <summary>Stops publication and synchronizes closure of the active media session.</summary>
    private void BeginClosing()
    {
        lock (_requestSync)
        {
            _closeRequested = true;
            _transitionMuteOwners.Add(_closingTransition);
            _voice.SetTransitionMuted(true);
            _pendingJoin?.Cancel();
            _synchronizationCancellation?.Cancel();
        }
    }

    private async Task StopLocalMediaImmediatelyAsync()
    {
        _voice.StopComfortNoise();
        if (Video is not null)
            try
            {
                await Video.StopAsync().ConfigureAwait(false);
            }
            catch
            {
                // The final closure reports cleanup failures after the in-flight operation is released.
            }

        try
        {
            await _voice.StopAsync().ConfigureAwait(false);
        }
        catch
        {
            // The final closure reports cleanup failures after the in-flight operation is released.
        }

        try
        {
            await _session.DisconnectAsync().ConfigureAwait(false);
        }
        catch
        {
            // The final closure reports cleanup failures after the in-flight operation is released.
        }
    }

    private void ReleaseJoinTransition(CancellationTokenSource request, bool connected = false)
    {
        lock (_requestSync)
        {
            if (ReferenceEquals(_pendingJoin, request))
            {
                _pendingJoin = null;
                if (connected && !_closeRequested) _transitionMuteOwners.Remove(_closingTransition);
            }

            if (_transitionMuteOwners.Remove(request))
                _voice.SetTransitionMuted(_transitionMuteOwners.Count != 0);
        }
    }

    private void PublishChanged()
    {
        PublishVoiceSounds();
        Changed?.Invoke(this);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeSync)
        {
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _lifetime.CancelAsync();
        BeginClosing();
        _session.StateChanged -= OnMediaStateChanged;
        _session.Disconnected -= OnMediaDisconnected;
        _voice.WorkerFailed -= OnWorkerFailed;
        _voice.SpeakingChanged -= OnSpeakingChanged;
        _voice.NoiseSuppressionChanged -= OnNoiseSuppressionChanged;
        _voice.SpeechActivationChanged -= OnSpeechActivationChanged;
        if (Video is not null) Video.Changed -= OnVideoChanged;
        await _roomJoins.WaitAsync().ConfigureAwait(false);
        await _operations.WaitAsync().ConfigureAwait(false);
        try
        {
            _changingRoom = true;
            await CloseCurrentCoreAsync().ConfigureAwait(false);
            List<Exception> errors = [];
            if (Video is not null)
                try
                {
                    await Video.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    errors.Add(error);
                }

            try
            {
                await _voice.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                errors.Add(error);
            }

            try
            {
                await _session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                errors.Add(error);
            }

            State = GlobalMediaState.Idle;
            PublishChanged();
            if (errors.Count != 0) throw new AggregateException("Voice owners were released with errors.", errors);
        }
        finally
        {
            _operations.Release();
            _roomJoins.Release();
            await _synchronizationLoop.ConfigureAwait(false);
            _lifetime.Dispose();
        }
    }
}
