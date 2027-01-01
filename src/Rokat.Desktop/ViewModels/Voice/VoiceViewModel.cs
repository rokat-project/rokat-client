using System.Collections.ObjectModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lucide.Avalonia;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Audio;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Media;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;
using Rokat.Desktop.Models.Voice;
using Rokat.Desktop.Services.Preferences;
using Rokat.Desktop.Services.Profiles;
using Rokat.Desktop.ViewModels.Video;
using Rokat.Media;
using Rokat.Media.Audio;
using Rokat.Media.Diagnostics;
using Rokat.Media.Input;
using Serilog;

namespace Rokat.Desktop.ViewModels.Voice;

/// <summary>Presents the global voice session independently of the selected server's text channels.</summary>
public sealed partial class VoiceViewModel : ObservableObject, IAsyncDisposable
{
    public bool HasBotMediaWarning => Participants.Any(participant => participant.IsBot &&
                                                                      (participant.ReceiveSources.Count > 0 ||
                                                                       participant.MediaAccessState != "Active"));

    public TextValue BotMediaWarning => TextValue.Format(TextValue.Resource("BotMediaRoomWarning"),
        TextValue.Join("; ", Participants.Where(participant => participant.IsBot &&
                                                               (participant.ReceiveSources.Count > 0 ||
                                                                participant.MediaAccessState != "Active"))
            .Select(participant =>
                TextValue.Raw("{0}: {1}", participant.DisplayName, participant.BotMediaDescription))));

    private static readonly PropertyInfo[] PresentationProperties = [.. typeof(VoiceViewModel).GetProperties()
        .Where(item => item.PropertyType == typeof(string) || item.PropertyType == typeof(TextValue) ||
                       item.Name is nameof(HasVoice) or nameof(HasRoomActions) or nameof(ShowJoinCancellation)
                           or nameof(IsAfk) or nameof(CurrentVoiceChannelId) or nameof(MediaState))];

    private readonly PresentationChangeTracker _presentationChanges = new();
    private readonly Dictionary<Guid, VoiceParticipantItem> _participantItemsByUser = [];
    private readonly HashSet<Guid> _activeParticipantIds = [];
    private readonly HashSet<string> _screenPublishers = new(StringComparer.Ordinal);
    private ProfileSession? _profileSession;

    internal void SetProfileSession(ProfileSession? session)
    {
        _profileSession = session;
        foreach (var participant in Participants) participant.SetProfileSession(session);
    }

    internal Task<MediaTransportDiagnostics?> ReadNetworkDiagnosticsAsync(CancellationToken cancellationToken)
    {
        return _media?.GetDiagnosticsAsync(cancellationToken) ?? Task.FromResult<MediaTransportDiagnostics?>(null);
    }

    private readonly Func<CancellationToken, Task<GlobalMediaCoordinator>> _create;
    private readonly IGlobalHotkeyService _hotkey;
    private readonly ILogger _logger;
    private readonly IEventSoundPlayer? _eventSounds;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly SemaphoreSlim _mediaTransitions;
    private GlobalMediaCoordinator? _media;
    private ServerContextEntry? _context;
    private ServerContextEntry? _voiceContext;
    private long _selectionVersion;
    private long _joinAttemptVersion;
    private bool _disposed;
    /// <summary>Keeps an operation's own failure independent of other voice notifications.</summary>
    private sealed record OperationError(string Code, bool Joining = false, AppApiException? Moderation = null)
    {
        public TextValue Message => Moderation is null
            ? DescribeCode(Code)
            : ModerationFeedback.ForException(Moderation, "VoiceError_Unavailable");
    }
    private OperationError? _operationError;
    private string? _mediaErrorCode;
    private GlobalMediaState? _loggedMediaState;
    private Guid? _loggedMediaSession;
    private string? _loggedMediaError;
    private int _hotkeyObserverFailureLogged;
    private int _hotkeyConfigurationFailureLogged;

    private readonly Dictionary<(Guid Instance, Guid User), IReadOnlyCollection<ChannelSummary>>
        _serverChannels = new();

    private readonly Lock _disposeSync = new();
    private Task? _disposeTask;
    private readonly Lock _joinSync = new();
    private CancellationTokenSource? _joinCancellation;
    private long _leaveVersion;
    private long _roomJoinPresentationVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ErrorText))]
    private partial bool HotkeyConfigurationFailed { get; set; }

    private ServerContextKey? _participantServer;
    private bool _refreshingDevices;
    private readonly DesktopAudioPreferences _audioPreferences;

    private readonly DesktopParticipantVolumePreferences _participantVolumePreferences =
        DesktopParticipantVolumePreferences.Load();

    /// <summary>Forgets gains in the live preference store after a server is retired.</summary>
    internal void ForgetServerPreferences(Guid instanceId) => _participantVolumePreferences.ForgetServer(instanceId);

    [ObservableProperty] public partial ChannelSummary? SelectedChannel { get; set; }
    [ObservableProperty] public partial AudioDeviceChoice? SelectedMicrophone { get; set; }
    [ObservableProperty] public partial AudioDeviceChoice? SelectedOutput { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RoomAudioStatus), nameof(RoomMicrophoneHelp), nameof(RoomAudioHelp))]
    [NotifyPropertyChangedFor(nameof(MuteActionLabel), nameof(DeafenActionLabel))]
    [NotifyPropertyChangedFor(nameof(EffectiveMuted))]
    public partial bool Muted { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RoomAudioStatus), nameof(RoomMicrophoneHelp), nameof(RoomOutputHelp), nameof(RoomAudioHelp))]
    [NotifyPropertyChangedFor(nameof(DeafenActionLabel))]
    [NotifyPropertyChangedFor(nameof(MuteActionLabel), nameof(EffectiveMuted))]
    public partial bool Deafened { get; set; }

    [ObservableProperty] public partial bool PushToTalk { get; set; }

    public NoiseSuppressionSettingsViewModel NoiseSuppression { get; }
    public bool DpdfNetEnabled => NoiseSuppression.IsAi;
    public bool WebRtcNoiseEnabled => NoiseSuppression.IsNormal;


    [NotifyPropertyChangedFor(nameof(PushToTalkKeyButtonLabel))]
    [ObservableProperty]
    private partial GlobalHotkeyKey[] PushToTalkKeys { get; set; }

    [ObservableProperty] public partial double MicrophoneVolume { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RoomStatusText), nameof(RoomActionLabel), nameof(RoomActionIcon),
        nameof(ShowJoinCancellation), nameof(HasRoomActions))]
    [NotifyCanExecuteChangedFor(nameof(LeaveCommand))]
    private partial string? JoiningRoomName { get; set; }

    public bool HasRoomActions => JoiningRoomName is not null || HasVoice;

    /// <summary>Shows cancellation while joining before a voice session exists.</summary>
    public bool ShowJoinCancellation => JoiningRoomName is not null && !HasVoice;

    [NotifyCanExecuteChangedFor(nameof(JoinCommand), nameof(RetryCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResetAudioProcessingCommand))]
    [ObservableProperty]
    public partial bool Busy { get; set; }

    public VoiceViewModel(Func<CancellationToken, Task<GlobalMediaCoordinator>> create,
        IGlobalHotkeyService hotkey, ILogger logger,
        SemaphoreSlim? mediaTransitions = null,
        VideoViewModel? video = null, Func<CancellationToken, Task<MicrophoneTestSession>>? createMicrophoneTest = null,
        IEventSoundPlayer? eventSounds = null)
        : this(DesktopAudioPreferences.Load(), create, hotkey, logger, mediaTransitions, video, createMicrophoneTest,
            eventSounds)
    {
    }

    internal VoiceViewModel(DesktopAudioPreferences audioPreferences,
        Func<CancellationToken, Task<GlobalMediaCoordinator>> create, IGlobalHotkeyService hotkey, ILogger logger,
        SemaphoreSlim? mediaTransitions, VideoViewModel? video,
        Func<CancellationToken, Task<MicrophoneTestSession>>? createMicrophoneTest, IEventSoundPlayer? eventSounds)
    {
        _audioPreferences = audioPreferences;
        NoiseSuppression = new NoiseSuppressionSettingsViewModel(this, audioPreferences);
        _create = create;
        _hotkey = hotkey;
        _logger = logger;
        _eventSounds = eventSounds;
        CurrentChannelSettings = new Administration.ChannelSettingsViewModel();
        _mediaTransitions = mediaTransitions ?? new SemaphoreSlim(1, 1);
        _createMicrophoneTest = createMicrophoneTest;
        _loadingAudioPreferences = true;
        MicrophoneVolume = _audioPreferences.MicrophoneGainPercent;
        OutputVolume = _audioPreferences.OutputGainPercent;
        IsComfortNoiseEnabled = _audioPreferences.IsComfortNoiseEnabled;
        ComfortNoiseVolumePercent = _audioPreferences.ComfortNoiseVolumePercent;
        PushToTalkKeys = _audioPreferences.PushToTalkKeys;
        PushToTalk = _audioPreferences.PushToTalk;
        AutomaticSoundLevelingEnabled = _audioPreferences.AutomaticSoundLevelingEnabled;
        SpeechActivationEnabled = _audioPreferences.SpeechActivationEnabled && !PushToTalk;
        SpeechActivationThreshold = _audioPreferences.SpeechActivationThreshold;
        IsOtherApplicationsDuckingEnabled = _audioPreferences.IsOtherApplicationsDuckingEnabled;
        OtherApplicationsVolumePercent = _audioPreferences.OtherApplicationsVolumePercent;
        if (SpeechActivationEnabled) AutomaticSoundLevelingEnabled = false;
        LoadWebRtcPreferences();
        DpdfNetAttenuationLimitDb = _audioPreferences.DpdfNetAttenuationLimitDb;
        _loadingAudioPreferences = false;
        if (_audioPreferences.SpeechActivationEnabled != SpeechActivationEnabled ||
            _audioPreferences.AutomaticSoundLevelingEnabled != AutomaticSoundLevelingEnabled)
        {
            _audioPreferences.SpeechActivationEnabled = SpeechActivationEnabled;
            _audioPreferences.AutomaticSoundLevelingEnabled = AutomaticSoundLevelingEnabled;
            _audioPreferences.Save();
        }

        Video = video;
        _hotkey.StateChanged += OnHotkeyChanged;
        if (PushToTalk) _ = ConfigureHotkeyAsync();
    }

    public event EventHandler? CurrentVoiceChanged;
    public event EventHandler? MicrophoneActivityChanged;
    public float MicrophoneLevel => _media?.MicrophoneLevel ?? 0;

    public IReadOnlyDictionary<Guid, float> GetParticipantMicrophoneLevels()
    {
        return _media?.GetParticipantMicrophoneLevels() ?? new Dictionary<Guid, float>();
    }

    public VideoViewModel? Video { get; }
    public ObservableCollection<ChannelSummary> Channels { get; } = [];
    public ObservableCollection<AudioDeviceChoice> Microphones { get; } = [];
    public ObservableCollection<AudioDeviceChoice> Outputs { get; } = [];
    public ObservableCollection<VoiceParticipantItem> Participants { get; } = [];

    [RelayCommand(CanExecute = nameof(CanExecuteJoin))]
    private Task Join() => JoinSelectedChannelAsync(CancellationToken.None);

    internal Task<TextValue?> JoinSelectedChannelAsync(CancellationToken cancellationToken)
    {
        var leaveVersion = Interlocked.Read(ref _leaveVersion);
        var entry = _context;
        var channel = SelectedChannel;
        if (entry is null || channel is null) return Task.FromResult<TextValue?>(null);
        var prepareDevices = _media is null || Microphones.Count == 0 || Outputs.Count == 0;
        var attemptVersion = Interlocked.Read(ref _joinAttemptVersion);
        return RunRoomJoinAsync(channel.Name,
            progress => Task.Run(() => JoinAsync(entry, channel, leaveVersion, attemptVersion, prepareDevices,
                progress, cancellationToken), cancellationToken), nameof(Join));
    }

    private bool CanExecuteJoin()
    {
        return _context?.IsConnected == true && VoiceChannelItem.AllowsJoin(SelectedChannel) && !Busy;
    }

    internal long LeaveRequestVersion => Interlocked.Read(ref _leaveVersion);

    internal void CancelPendingJoinAttempt()
    {
        lock (_joinSync)
        {
            Interlocked.Increment(ref _joinAttemptVersion);
            _joinCancellation?.Cancel();
        }

        _media?.CancelPendingJoin();
    }

    [RelayCommand(CanExecute = nameof(CanExecuteLeave))]
    private Task LeaveAsync()
    {
        return LeaveVoiceAsync();
    }

    private bool CanExecuteLeave() => HasRoomActions;

    [RelayCommand(CanExecute = nameof(CanExecuteRetry))]
    private Task RetryAsync()
    {
        return RunAsync(() => _media?.ReconnectAsync() ?? Task.CompletedTask);
    }

    private bool CanExecuteRetry()
    {
        return HasVoice && !Busy;
    }

    public bool HasVoice => _media?.CurrentVoice is not null;
    internal bool HasSpeakingParticipants => _media?.HasSpeakingParticipants == true;
    internal bool IsMediaConnected => HasVoice && _media?.State == GlobalMediaState.Connected;
    public bool IsAfk => _media?.CurrentVoice?.IsAfk == true;
    internal CurrentVoiceSession? CurrentVoiceSession => _media?.CurrentVoice;
    internal CurrentVoiceSession? PlaybackSession => _media?.PlaybackSession;

    /// <summary>Reads the current room's SFU-confirmed microphone publication without waiting for HTTP presence.</summary>
    internal VoiceMicrophoneState GetLocalMicrophoneState(Guid userId)
    {
        return _media is { } media
            ? GetMicrophoneState(media, userId, true)
            : VoiceMicrophoneState.Unknown;
    }

    internal void ApplyVoicePresence(ServerContextKey server, VoiceChannelPresenceDto snapshot)
    {
        _media?.ApplyVoicePresence(server, snapshot);
    }

    internal IReadOnlyList<MediaRemoteTrack> RemoteTracks => _media?.RemoteTracks ?? [];

    internal VoiceMicrophoneState GetParticipantMicrophoneState(Guid userId, string identity)
    {
        return _media is { } media
            ? GetMicrophoneState(media, userId, false, identity)
            : VoiceMicrophoneState.Unknown;
    }

    internal Task ApplyAfkStateAsync(ServerContextKey server, Guid sessionId, AfkStateResponse state,
        CancellationToken ct)
    {
        return _media?.ApplyAfkStateAsync(server, sessionId, state, ct) ?? Task.CompletedTask;
    }

    public Guid? CurrentVoiceChannelId => _media?.CurrentVoice?.ChannelId;
    public ServerContextKey? CurrentVoiceServer => _media?.CurrentVoice?.Server;

    public TextValue CurrentVoiceText => _media?.CurrentVoice is { } voice
        ? $"{voice.ServerName} / {voice.ChannelName}"
        : TextValue.Resource("VoiceState_Idle");

    public GlobalMediaState MediaState => _media?.State ?? GlobalMediaState.Idle;

    public TextValue RoomStatusText => JoiningRoomName is { } name
        ? TextValue.Resource("VoiceRoomJoining", name)
        : _media switch
        {
            { CurrentVoice: { } room, State: GlobalMediaState.Connected } =>
                TextValue.Resource("VoiceRoomConnected", room.ChannelName),
            { CurrentVoice: { } room, State: GlobalMediaState.Reconnecting } =>
                TextValue.Resource("VoiceRoomReconnecting", room.ChannelName),
            { CurrentVoice: not null, State: GlobalMediaState.Failed } => TextValue.Resource("VoiceState_Failed"),
            _ => TextValue.Resource("VoiceState_Idle")
        };

    public TextValue RoomActionLabel => TextValue.Resource(JoiningRoomName is null ? "VoiceRoomLeave" : "UiCancelConnection");
    public LucideIconKind RoomActionIcon => JoiningRoomName is null ? LucideIconKind.PhoneOff : LucideIconKind.X;

    public TextValue RoomAudioStatus => Deafened ? TextValue.Resource("VoiceRoomSoundOff") :
        Muted ? TextValue.Resource("VoiceMicState_Muted") : string.Empty;

    public TextValue RoomMicrophoneHelp => EffectiveMuted ? TextValue.Resource("VoiceRoomMicOffHint") : string.Empty;
    public TextValue RoomOutputHelp => Deafened ? TextValue.Resource("VoiceRoomSoundOffHint") : string.Empty;
    public TextValue RoomAudioHelp => Deafened ? RoomOutputHelp : RoomMicrophoneHelp;

    public bool EffectiveMuted
    {
        get => Muted || Deafened;
        set
        {
            Muted = value;
            if (!value) Deafened = false;
        }
    }

    public TextValue MuteActionLabel => TextValue.Resource(EffectiveMuted ? "UiUnmuteMicrophone" : "UiMuteMicrophone");
    public TextValue DeafenActionLabel => TextValue.Resource(!Deafened ? "VoiceDeafen" :
        Muted ? "UiEnableSound" : "VoiceUndeafen");

    public TextValue ErrorText { get => PresentationChangeTracker.StableText(ref field, DescribeError()); } = string.Empty;

    private TextValue DescribeError()
    {
        if (_operationError is { Moderation: not null } moderation) return moderation.Message;
        if (PushToTalk && (_hotkey.Failure is not null || HotkeyConfigurationFailed))
            return TextValue.Resource("VoiceError_Hotkey");
        if (SpeechActivationEnabled && !PushToTalk && _microphoneTest is null &&
            _media?.SpeechActivationState == SpeechActivationState.Unavailable)
            return TextValue.Resource("VoiceSpeechActivationState_Unavailable");
        if (_operationError is { } operation) return operation.Message;
        return _mediaErrorCode is { } error ? DescribeCode(error) : string.Empty;
    }

    private static TextValue DescribeCode(string code) =>
        TextValue.Resource(code switch
        {
            "ArchivedChannel" => "VoiceError_ChannelArchived",
            "Unreachable" => "ConnectionError_Unreachable",
            "Timeout" => "ConnectionError_Timeout",
            _ => $"VoiceError_{code}"
        }).Or("VoiceError_Unavailable");

    public TextValue DpdfNetStatusText
    {
        get
        {
            if (!DpdfNetEnabled) return string.Empty;
            var state = _microphoneTest?.NoiseSuppressionState ?? _media?.NoiseSuppressionState;
            return state == VoiceNoiseSuppressionState.Unavailable
                ? TextValue.Resource("VoiceDpdfNetUnavailable")
                : string.Empty;
        }
    }


    private async Task<TextValue?> RunRoomJoinAsync(string roomName, Func<MediaJoinProgress, Task> operation,
        [CallerMemberName] string operationName = "")
    {
        var progress = new MediaJoinProgress();
        var version = ++_roomJoinPresentationVersion;
        JoiningRoomName = roomName;
        try
        {
            var failure = await RunAsync(() => operation(progress), operationName, join: progress);
            return failure?.Message;
        }
        finally
        {
            if (version == _roomJoinPresentationVersion) JoiningRoomName = null;
        }
    }

    // Settings share the media-operation queue, but do not put unrelated controls into a busy state.
    private Task RunAudioSettingsAsync(Func<Task> operation, [CallerMemberName] string operationName = "")
    {
        return RunAsync(operation, operationName, audioSettings: true);
    }

    private async Task<OperationError?> RunAsync(Func<Task> operation, [CallerMemberName] string operationName = "",
        bool audioSettings = false, MediaJoinProgress? join = null)
    {
        try
        {
            await _operations.WaitAsync(_lifetime.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return null;
        }

        if (!audioSettings) Busy = true;
        // Opening audio settings enumerates devices without retrying the failed room join.
        if (!audioSettings || _operationError is not { Joining: true }) _operationError = null;
        var operationVoice = _media?.CurrentVoice;
        var joining = join is not null;
        var instanceId = joining ? _context?.InstanceId : operationVoice?.Server.InstanceId ?? _context?.InstanceId;
        var channelId = joining ? SelectedChannel?.Id : operationVoice?.ChannelId ?? SelectedChannel?.Id;
        var ownsMediaTransition = false;
        try
        {
            RefreshPresentation();
            await _mediaTransitions.WaitAsync(_lifetime.Token).ConfigureAwait(true);
            ownsMediaTransition = true;
            _lifetime.Token.ThrowIfCancellationRequested();
            await operation().ConfigureAwait(true);
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception)
        {
            var api = exception as AppApiException;
            var code = join is not null ? MediaJoinFailure.GetCode(exception, join.Stage)
                : audioSettings ? api?.ServerCode ?? "Unavailable"
                : _media?.ErrorCode ?? MediaJoinFailure.GetCode(exception);
            _operationError = new OperationError(code, joining,
                api?.ServerCode is ApiErrorCodes.MemberTimedOut or ApiErrorCodes.AutoModBlocked ? api : null);
            _logger.WriteSafeFailure(exception, $"Voice.{operationName}", instanceId: instanceId, channelId: channelId,
                sessionId: joining ? null : operationVoice?.SessionId, stage: join?.Stage.ToString());
            return _operationError;
        }
        finally
        {
            if (ownsMediaTransition) _mediaTransitions.Release();
            if (!audioSettings) Busy = false;
            RefreshPresentation();
            _operations.Release();
        }
    }

    private void OnMediaChanged(GlobalMediaCoordinator media)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            // A delayed idle/media event must not erase the error from the user's last failed operation.
            _mediaErrorCode = media.ErrorCode;
            if (!Busy && media is { State: GlobalMediaState.Connected, CurrentVoice: { } recovered } &&
                _loggedMediaSession != recovered.SessionId) _operationError = null;
            if (_loggedMediaState != media.State || _loggedMediaSession != media.CurrentVoice?.SessionId ||
                _loggedMediaError != media.ErrorCode)
            {
                _loggedMediaState = media.State;
                _loggedMediaSession = media.CurrentVoice?.SessionId;
                _loggedMediaError = media.ErrorCode;
                _logger.Information(
                    "Voice lifecycle changed. State={State} InstanceId={InstanceId} ChannelId={ChannelId} SessionId={SessionId} HasError={HasError}",
                    media.State, media.CurrentVoice?.Server.InstanceId, media.CurrentVoice?.ChannelId,
                    media.CurrentVoice?.SessionId, media.ErrorCode is not null);
            }

            if (_participantServer != media.CurrentVoice?.Server)
            {
                _participantServer = media.CurrentVoice?.Server;
                Participants.Clear();
            }

            var participants = media.Participants;
            _activeParticipantIds.Clear();
            foreach (var participant in participants) _activeParticipantIds.Add(participant.UserId);
            for (var index = 0; index < Participants.Count;)
            {
                if (_activeParticipantIds.Contains(Participants[index].UserId))
                    index++;
                else
                    Participants.RemoveAt(index);
            }

            _participantItemsByUser.Clear();
            foreach (var item in Participants) _participantItemsByUser.TryAdd(item.UserId, item);
            _screenPublishers.Clear();
            foreach (var track in media.RemoteTracks)
                if (track is { Source: MediaTrackSource.Screen, Kind: MediaTrackKind.Video })
                    _screenPublishers.Add(track.ParticipantIdentity);

            string? localScreenIdentity = null;
            if (media is { State: GlobalMediaState.Connected, Video.IsScreenPublishing: true })
                foreach (var participant in participants)
                    if (participant.SessionId == media.CurrentVoice?.SessionId)
                    {
                        localScreenIdentity = participant.Identity;
                        break;
                    }
            foreach (var participant in participants)
            {
                if (!_participantItemsByUser.TryGetValue(participant.UserId, out var item))
                {
                    var server = media.CurrentVoice?.Server;
                    var gain = server is not null
                        ? _participantVolumePreferences.Get(server.InstanceId, participant.UserId,
                            media.GetParticipantVolume(participant.UserId))
                        : media.GetParticipantVolume(participant.UserId);
                    media.SetParticipantVolume(participant.UserId, gain);
                    item = new VoiceParticipantItem(participant, value =>
                    {
                        if (server is null || media.CurrentVoice?.Server != server) return;
                        media.SetParticipantVolume(participant.UserId, value);
                        _participantVolumePreferences.Set(server.InstanceId, participant.UserId, value);
                    }, gain, _profileSession);
                    Participants.Add(item);
                    _participantItemsByUser.Add(participant.UserId, item);
                }
                else
                {
                    item.DisplayName = participant.DisplayName;
                }

                item.SessionId = participant.SessionId;
                item.IsBot = participant.IsBot;
                item.ReceiveSources = participant.ReceiveSources ?? [];
                item.MediaAccessState = participant.MediaAccessState;
                item.IsSpeaking = media.IsParticipantSpeaking(participant.UserId);
                item.IsLocal = participant.SessionId == media.CurrentVoice?.SessionId;
                item.IsDeafened = item.IsLocal ? media.IsDeafened : participant.IsDeafened;
                item.IsScreenSharing = GetScreenSharingState(media, participant, _screenPublishers);
                item.IsWatchingOwnStream = !item.IsLocal && localScreenIdentity is not null &&
                                           participant.WatchingScreenIdentity == localScreenIdentity;
                item.MicrophoneState =
                    GetMicrophoneState(media, participant.UserId, item.IsLocal, participant.Identity);
            }

            RefreshPresentation();
            OnPropertyChanged(nameof(HasBotMediaWarning));
            RefreshCurrentChannelSettings();
            Video?.RefreshParticipants();
            CurrentVoiceChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private void OnSpeakingChanged(VoiceSpeakingChanged change)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && _participantItemsByUser.TryGetValue(change.UserId, out var participant))
                // The change is raised for one media identity; the row represents the whole user.
                participant.IsSpeaking = _media?.IsParticipantSpeaking(change.UserId) == true;
            if (!_disposed) MicrophoneActivityChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private static bool GetScreenSharingState(GlobalMediaCoordinator media, VoiceParticipantResponse participant,
        HashSet<string> screenPublishers)
    {
        if (media.State != GlobalMediaState.Connected || media.CurrentVoice is not { } voice) return false;
        if (participant.SessionId == voice.SessionId) return media.Video?.IsScreenPublishing == true;
        // The room's publication snapshot includes unsubscribed streams, so this
        // indicator does not depend on whether the user is watching the stream.
        if (media.Video is not null)
            return screenPublishers.Contains(participant.Identity);
        return participant.PublishedSources?.Contains("screen_share", StringComparer.Ordinal) == true;
    }

    private VoiceMicrophoneState GetMicrophoneState(GlobalMediaCoordinator media,
        Guid userId, bool local, string? identity = null)
    {
        if (media.State != GlobalMediaState.Connected) return VoiceMicrophoneState.Unknown;
        var restricted = media.VoiceState?.Restrictions.Any(restriction => restriction.UserId == userId &&
                                                                           restriction.DeniedPublishSources.Contains(
                                                                               "microphone", StringComparer.Ordinal) &&
                                                                           (restriction.ExpiresAt is null ||
                                                                            media.ServerUtcNow is not { } now ||
                                                                            restriction.ExpiresAt > now)) == true;
        if (restricted || (local && !media.CanPublishMicrophone)) return VoiceMicrophoneState.Restricted;
        if (local)
        {
            if (media.IsMuted || media.IsDeafened) return VoiceMicrophoneState.Muted;
            if (media.IsPushToTalkEnabled && !IsCurrentPushToTalkPressed(_hotkey.Current))
                return VoiceMicrophoneState.PushToTalkWaiting;
            return media.IsMicrophonePublishing ? VoiceMicrophoneState.Open : VoiceMicrophoneState.NotPublished;
        }

        var microphones = media.RemoteTracks.Where(track => track.ParticipantIdentity == identity &&
                                                            track.Source == MediaTrackSource.Microphone).ToArray();
        if (microphones.Length == 0) return VoiceMicrophoneState.NotPublished;
        if (microphones.Any(track => track.IsMuted == false)) return VoiceMicrophoneState.Open;
        return microphones.All(track => track.IsMuted == true)
            ? VoiceMicrophoneState.Muted
            : VoiceMicrophoneState.Published;
    }

    private void OnHotkeyChanged(object? sender, GlobalHotkeyStateChangedEventArgs args)
    {
        var latch = _hotkey.Current;
        var hotkeyFailure = latch.Failure;
        if (hotkeyFailure is null)
        {
            // Avoid an atomic write for ordinary key-state notifications; clear only a prior episode.
            if (Volatile.Read(ref _hotkeyObserverFailureLogged) != 0)
                Interlocked.Exchange(ref _hotkeyObserverFailureLogged, 0);
        }
        else RecordHotkeyObserverFailure(hotkeyFailure);
        _media?.SetPushToTalkPressed(!_disposed && !IsAssigningPushToTalkKey && PushToTalk &&
                                     IsCurrentPushToTalkPressed(latch));
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed) OnPropertyChanged(nameof(ErrorText));
        });
    }

    private bool IsCurrentPushToTalkPressed(PushToTalkLatchSnapshot latch) =>
        latch is { IsEnabled: true, IsPressed: true, Failure: null } &&
        (latch.Keys is { } keys ? keys.SequenceEqual(PushToTalkKeys) :
            PushToTalkKeys is [var singleKey] && singleKey == latch.Key);

    private async Task ConfigureHotkeyAsync()
    {
        _media?.SetPushToTalkEnabled(PushToTalk);
        _media?.SetPushToTalkPressed(false);
        try
        {
            await _hotkey.ConfigureAsync(PushToTalkKeys, PushToTalk && !IsAssigningPushToTalkKey, _lifetime.Token)
                .ConfigureAwait(false);
            Interlocked.Exchange(ref _hotkeyConfigurationFailureLogged, 0);
            if (!_disposed) await Dispatcher.UIThread.InvokeAsync(() => { HotkeyConfigurationFailed = false; });
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            var observerFailure = _hotkey.Failure;
            if (observerFailure is not null &&
                (ReferenceEquals(exception, observerFailure) || ReferenceEquals(exception.InnerException, observerFailure)))
                RecordHotkeyObserverFailure(observerFailure);
            else if (!_disposed && Interlocked.Exchange(ref _hotkeyConfigurationFailureLogged, 1) == 0)
            {
                _logger.WriteSafeFailure(exception, "Voice.PushToTalk", stage: "Configure",
                    failureCode: "HotkeyConfigurationFailed");
            }
            if (!_disposed)
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!_disposed) HotkeyConfigurationFailed = true;
                });
        }
    }

    private void RecordHotkeyObserverFailure(Exception error)
    {
        if (!_disposed && Interlocked.Exchange(ref _hotkeyObserverFailureLogged, 1) == 0)
            _logger.WriteSafeFailure(error, "Voice.PushToTalk", stage: "NativeObserver",
                failureCode: "HotkeyObserverFailed");
    }

    partial void OnMutedChanged(bool value)
    {
        _media?.SetMuted(value);
    }

    partial void OnDeafenedChanged(bool value)
    {
        _media?.SetDeafened(value);
    }

    partial void OnPushToTalkChanged(bool value)
    {
        if (_loadingAudioPreferences) return;
        if (value) SpeechActivationEnabled = false;
        _audioPreferences.PushToTalk = value;
        _audioPreferences.Save();
        _media?.SetMicrophoneActivation(BuildMicrophoneActivation());
        _microphoneTest?.SetMicrophoneActivation(BuildMicrophoneActivation());
        OnPropertyChanged(nameof(SpeechActivationStatusText));
        ResetMicrophoneMeasurements();
        if (!value && IsAssigningPushToTalkKey) CancelPushToTalkKeyAssignment();
        else _ = ConfigureHotkeyAsync();
    }

    partial void OnPushToTalkKeysChanged(GlobalHotkeyKey[] value)
    {
        if (_loadingAudioPreferences || value.Length == 0) return;
        _audioPreferences.PushToTalkKeys = value;
        _audioPreferences.Save();
        if (!IsAssigningPushToTalkKey) _ = ConfigureHotkeyAsync();
    }

    partial void OnMicrophoneVolumeChanged(double value)
    {
        if (_loadingAudioPreferences || _disposed) return;
        _audioPreferences.MicrophoneGainPercent = Math.Clamp(value, 0, 200);
        _audioPreferences.Save();
        _media?.SetMicrophoneGain((float)(_audioPreferences.MicrophoneGainPercent / 100));
        _microphoneTest?.SetMicrophoneGain((float)(_audioPreferences.MicrophoneGainPercent / 100));
        ResetMicrophoneMeasurements();
    }

    private void RefreshPresentation()
    {
        foreach (var propertyName in _presentationChanges.ChangedProperties(this, PresentationProperties))
            OnPropertyChanged(propertyName);

        UpdateCommands();
    }

    private void UpdateCommands()
    {
        foreach (var command in new[]
                 {
                     JoinCommand, LeaveCommand, RetryCommand
                 }) command.NotifyCanExecuteChanged();
    }
}
