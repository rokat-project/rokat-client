using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Lucide.Avalonia;
using Rokat.Desktop.Controls.Administration;
using Rokat.Desktop.Infrastructure.Collections;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Profile;
using Rokat.Desktop.Services.Profiles;
using Rokat.Desktop.ViewModels.Video;

namespace Rokat.Desktop.Models.Voice;

/// <summary>Preserves a room's navigation metadata while clearing unconfirmed counts and participant publications.</summary>
public sealed partial class VoiceChannelItem(ChannelSummary summary, ProfileSession? profile = null) : ObservableObject
{
    private ProfileSession? _profile = profile;
    private VoiceChannelPresenceDto? _presence;
    private readonly List<VoiceChannelMemberItem> _confirmedParticipants = [];
    private Guid? _projectedUserId;
    private Guid? _projectedSessionId;
    private Guid? _retiredSessionId;
    private VoiceChannelMemberItem? _projectedParticipant;
    public ChannelSummary Summary { get; private set; } = summary;
    public string Name => Summary.Name;
    public bool IsAfk => Summary.IsAfk;
    public LucideIconKind IconKind => ChannelIconCatalog.TryGetKind(Summary.IconKey, out var kind)
        ? kind
        : IsAfk ? LucideIconKind.Moon : LucideIconKind.Volume2;

    [ObservableProperty] public partial bool IsWorkspaceSelected { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavigationHint), nameof(NavigationTooltip))]
    public partial bool IsConnected { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NavigationHint), nameof(NavigationTooltip),
        nameof(ShowEmptyWorkspace), nameof(ShowWorkspaceStatus), nameof(WorkspaceStatus))]
    public partial bool IsJoining { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasJoinError), nameof(CanRetryJoin), nameof(ShowEmptyWorkspace),
        nameof(ShowWorkspaceStatus))]
    public partial TextValue? JoinError { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRetryJoin))]
    internal partial bool JoinAvailable { get; set; }

    public bool HasJoinError => JoinError is not null;
    public bool CanRetryJoin => HasJoinError && JoinAvailable && AllowsJoin(Summary);

    internal static bool AllowsJoin(ChannelSummary? channel) =>
        channel is { IsArchived: false } &&
        channel.Permissions.HasFlag(ChannelPermission.ViewChannel | ChannelPermission.Connect);

    public TextValue NavigationHint => IsJoining ? TextValue.Resource("UiConnecting") :
        IsConnected ? TextValue.Join(", ", TextValue.Resource("VoiceState_Connected"), CountDescription,
            TextValue.Resource("VoiceRoomShow")) :
        Summary.IsArchived ? CountDescription :
        TextValue.Join(", ", CountDescription, TextValue.Resource("VoiceRoomOpenAndJoin"));
    public TextValue NavigationTooltip => TextValue.Join("\n", Name, NavigationHint);
    public ObservableCollection<VoiceChannelMemberItem> Participants { get; } = [];

    public int? ActiveCount
    {
        get
        {
            if (_presence is not { } presence) return _projectedParticipant is null ? null : 1;
            var replaced = _projectedUserId.HasValue || _retiredSessionId.HasValue
                ? presence.Participants.Count(item => ReplacesParticipant(item.UserId, item.SessionId))
                : 0;
            return Math.Max(0, presence.ActiveCount - replaced) + (_projectedParticipant is null ? 0 : 1);
        }
    }

    public int? MaxParticipants => _presence is { } presence ? presence.MaxParticipants : Summary.MaxParticipants;
    public string PresenceState { get; private set; } = "Loading";

    public string CountText => MaxParticipants is { } maximum
        ? ActiveCount is { } count ? $"{count:00}/{maximum:00}" : "—"
        : string.Empty;

    public TextValue StatusText => TextValue.Resource($"VoicePresence{PresenceState}");

    public TextValue CountDescription => ActiveCount is { } count
        ? MaxParticipants is { } maximum
            ? TextValue.Format(TextValue.Resource("VoicePresenceCountLimited"), count, maximum)
            : TextValue.Format(TextValue.Resource("VoicePresenceCountUnlimited"), count)
        : StatusText;

    public bool HasWorkspaceParticipantCount => ActiveCount is not null;
    public TextValue WorkspaceParticipantCount => ActiveCount is { } count
        ? TextValue.Format(TextValue.Resource("VoiceRoomParticipantCount"), count)
        : string.Empty;
    public bool ShowEmptyWorkspace => PresenceState == "Ready" && !IsJoining && !HasJoinError && Participants.Count == 0;
    public bool ShowWorkspaceStatus => IsJoining || (!HasJoinError && PresenceState != "Ready");
    public TextValue WorkspaceStatus => IsJoining ? TextValue.Resource("UiConnecting") : StatusText;

    internal void UpdateSummary(ChannelSummary value)
    {
        Summary = value;
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(CanRetryJoin));
        OnPropertyChanged(nameof(IconKind));
        RefreshPresentationText();
    }

    internal void Apply(VoiceChannelPresenceDto value)
    {
        // Deserialized heartbeat snapshots have new list instances even when every participant is unchanged.
        // Preserve the row owners and local speaking/watch state until server data actually changes.
        if (_presence is { } previous && previous.RoomId == value.RoomId && previous.State == value.State
            && previous.ActiveCount == value.ActiveCount && previous.MaxParticipants == value.MaxParticipants
            && _confirmedParticipants.Count == value.Participants.Count
            && _confirmedParticipants.Zip(value.Participants).All(pair => pair.First.Matches(pair.Second)))
        {
            _presence = value;
            if (PresenceState == "Ready") return;

            PresenceState = "Ready";
            RefreshPresentationText();

            return;
        }

        _presence = value;
        PresenceState = "Ready";
        var existing = _confirmedParticipants.ToDictionary(item => (item.UserId, item.SessionId));
        var reconciled = new List<VoiceChannelMemberItem>(value.Participants.Count);
        foreach (var participant in value.Participants)
        {
            var key = (participant.UserId, participant.SessionId);
            if (existing.TryGetValue(key, out var row))
            {
                row.ApplyPresence(participant);
                reconciled.Add(row);
            }
            else
                reconciled.Add(new VoiceChannelMemberItem(participant, _profile, Summary.Id));
        }

        _confirmedParticipants.Clear();
        _confirmedParticipants.AddRange(reconciled);
        ProjectParticipants(IsJoining);
        RefreshPresentationText();
    }

    internal VoiceChannelMemberItem ConnectedParticipant(Guid userId, string displayName)
    {
        if (_projectedParticipant is { IsConnecting: false } local && local.UserId == userId) return local;
        var participant = new VoiceParticipantResponse(userId, displayName, Guid.Empty, string.Empty,
            _profile?.Profile?.AvatarVersion ?? 0);
        return new VoiceChannelMemberItem(participant, _profile, Summary.Id);
    }

    /// <summary>Projects only the local user's desired placement while leaving the server snapshot intact.</summary>
    internal void SetLocalPlacement(Guid? userId, VoiceChannelMemberItem? participant, Guid? sessionId)
    {
        if (_projectedUserId == userId && _projectedSessionId == sessionId &&
            ReferenceEquals(_projectedParticipant, participant)) return;
        // A late snapshot may still contain the admission we left. A new device can already own another one.
        if (_projectedSessionId.HasValue && sessionId is null) _retiredSessionId = _projectedSessionId;
        _projectedUserId = userId;
        _projectedSessionId = sessionId;
        _projectedParticipant = participant;
        ProjectParticipants(IsJoining);
        RefreshPresentationText();
    }

    private bool ReplacesParticipant(Guid userId, Guid sessionId) =>
        _projectedUserId is { } local ? userId == local : sessionId == _retiredSessionId;

    private void ProjectParticipants(bool joining)
    {
        var desired = _confirmedParticipants.Where(item => !ReplacesParticipant(item.UserId, item.SessionId)).ToList();
        if (_projectedParticipant is { } local)
        {
            var confirmed = !joining
                ? _confirmedParticipants.FirstOrDefault(item => item.UserId == local.UserId &&
                                                                item.SessionId == _projectedSessionId)
                : null;
            desired.Add(confirmed ?? local);
        }

        // Keep unaffected row owners so avatar, speaking and watch state survive local movement.
        ObservableCollectionReconciler.Replace(Participants, desired);
    }

    partial void OnIsJoiningChanged(bool value)
    {
        ProjectParticipants(value);
    }

    internal void SetProfileSession(ProfileSession? profile)
    {
        _profile = profile;
        foreach (var participant in _confirmedParticipants) participant.SetProfileSession(profile);
        _projectedParticipant?.SetProfileSession(profile);
    }

    internal void SetWorkspaceSelected(bool value) => IsWorkspaceSelected = value;

    internal void ClearPresence(string state)
    {
        _presence = null;
        PresenceState = state;
        _confirmedParticipants.Clear();
        ProjectParticipants(IsJoining);
        RefreshPresentationText();
    }

    internal void MarkPresenceStale()
    {
        PresenceState = "Recovering";
        RefreshPresentationText();
    }

    private void RefreshPresentationText()
    {
        foreach (var property in new[]
                 {
                     nameof(Name), nameof(IsAfk), nameof(ActiveCount), nameof(MaxParticipants), nameof(PresenceState),
                     nameof(CountText), nameof(StatusText), nameof(CountDescription), nameof(NavigationHint),
                     nameof(NavigationTooltip), nameof(HasWorkspaceParticipantCount),
                     nameof(WorkspaceParticipantCount), nameof(ShowEmptyWorkspace), nameof(ShowWorkspaceStatus),
                     nameof(WorkspaceStatus)
                 }) OnPropertyChanged(property);
        foreach (var participant in Participants) participant.RefreshPresentationText();
    }
}

/// <summary>Presents a server-confirmed participant with a stable avatar placeholder, microphone and live publication status.</summary>
public sealed partial class VoiceChannelMemberItem : ObservableObject
{
    private readonly ProfileSession? _profile;
    private VoiceParticipantResponse _source;
    private bool? _liveOverride;

    public VoiceChannelMemberItem(VoiceParticipantResponse source, ProfileSession? profile = null,
        Guid channelId = default, bool connecting = false)
    {
        _source = source;
        _profile = profile;
        ChannelId = channelId;
        IsConnecting = connecting;
        IsDeafened = source.IsDeafened;
        HasScreenStream = source.PublishedSources?.Contains("screen_share", StringComparer.Ordinal) == true;
        Avatar = profile?.GetAvatar(source.UserId) ?? new AvatarImageItem();
        Nickname = profile?.GetNickname(source.UserId) ?? new Infrastructure.Appearance.RoleNicknameAppearance();
    }

    internal bool Matches(VoiceParticipantResponse other)
    {
        return _source.UserId == other.UserId && _source.DisplayName == other.DisplayName &&
               _source.SessionId == other.SessionId
               && _source.Identity == other.Identity && _source.AvatarVersion == other.AvatarVersion &&
               _source.MicState == other.MicState && _source.IsDeafened == other.IsDeafened
               && _source.WatchingScreenIdentity == other.WatchingScreenIdentity
               && _source.IsBot == other.IsBot && _source.MediaAccessState == other.MediaAccessState
               && (_source.ReceiveSources ?? []).SequenceEqual(other.ReceiveSources ?? [], StringComparer.Ordinal)
               && (_source.PublishedSources ?? []).SequenceEqual(other.PublishedSources ?? [], StringComparer.Ordinal);
    }

    /// <summary>Refreshes server facts while retaining transient media and speaking state on this row.</summary>
    internal void ApplyPresence(VoiceParticipantResponse value)
    {
        if (_source.UserId != value.UserId || _source.SessionId != value.SessionId)
            throw new ArgumentException("A participant row can only be updated for its own session.", nameof(value));
        var userChanged = _source.DisplayName != value.DisplayName || _source.AvatarVersion != value.AvatarVersion;
        var previous = _source;
        _source = value;
        if (userChanged) SetProfileSession(_profile);
        if (previous.IsDeafened != value.IsDeafened) IsDeafened = value.IsDeafened;
        foreach (var property in new[]
                 {
                     nameof(DisplayName), nameof(Initials), nameof(Identity), nameof(IsBot),
                     nameof(HasBotMediaStatus), nameof(BotMediaDescription), nameof(ServerIsDeafened),
                     nameof(ServerHasScreenStream), nameof(IsLive), nameof(IsCameraOnly), nameof(EffectiveMicState),
                     nameof(IsMicrophoneActive), nameof(IsMicrophoneMuted), nameof(IsMicrophoneUnavailable),
                     nameof(MicrophoneStateText)
                 })
            OnPropertyChanged(property);
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WatchHint))]
    private partial string WatchHintKey { get; set; } = "VideoJoinFirst";

    public Guid UserId => _source.UserId;
    internal Guid SessionId => _source.SessionId;
    public bool IsBot => _source.IsBot;

    public bool HasBotMediaStatus =>
        _source.IsBot && ((_source.ReceiveSources?.Count ?? 0) > 0 || _source.MediaAccessState != "Active");

    public TextValue BotMediaDescription =>
        BotMediaPresentation.Describe(_source.MediaAccessState);

    public bool IsConnecting { get; }
    public bool ServerIsDeafened => _source.IsDeafened;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMicrophoneActive), nameof(IsMicrophoneMuted),
        nameof(IsMicrophoneUnavailable), nameof(MicrophoneStateText))]
    private partial VoiceMicrophoneState? LocalMicrophoneState { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMicrophoneActive), nameof(IsMicrophoneMuted),
        nameof(IsMicrophoneUnavailable), nameof(MicrophoneStateText))]
    public partial bool IsDeafened { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VoiceRingScale))]
    public partial double VoiceRingOpacity { get; private set; }

    public double VoiceRingScale => 1 + VoiceRingOpacity * 0.08;

    public void UpdateVoiceLevel(double level, double elapsed)
    {
        VoiceRingOpacity = Math.Max(level, VoiceRingOpacity - elapsed / 0.5);
    }

    internal void UpdateLocalMicrophoneState(VoiceMicrophoneState microphoneState)
    {
        LocalMicrophoneState = microphoneState;
    }

    public Guid ChannelId { get; }
    public string Identity => _source.Identity;

    [ObservableProperty]
    public partial bool IsSpeaking { get; private set; }
    [ObservableProperty] public partial bool IsLocalUser { get; internal set; }
    [ObservableProperty] public partial RemoteStreamTileViewModel? ScreenStreamPreview { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCameraOnly))]
    public partial bool HasScreenStream { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WatchLabel))]
    public partial bool IsWatching { get; private set; }

    [ObservableProperty] public partial bool CanWatch { get; private set; }

    [ObservableProperty]
    public partial bool IsWatchingOwnStream { get; internal set; }

    public bool ServerHasScreenStream =>
        _source.PublishedSources?.Contains("screen_share", StringComparer.Ordinal) == true;

    public TextValue WatchLabel => TextValue.Resource("VideoWatchStream");
    public TextValue WatchHint => TextValue.Resource(WatchHintKey);

    internal void ApplyMediaState(bool speaking, bool deafened, bool hasScreen, bool canWatch, bool watching,
        string hintKey, VoiceMicrophoneState? localMicrophoneState,
        bool? isLive = null)
    {
        IsSpeaking = speaking;
        IsDeafened = deafened;
        LocalMicrophoneState = localMicrophoneState;
        HasScreenStream = hasScreen;
        if (_liveOverride != isLive)
        {
            _liveOverride = isLive;
            OnPropertyChanged(nameof(IsLive));
            OnPropertyChanged(nameof(IsCameraOnly));
        }

        CanWatch = canWatch;
        IsWatching = watching;
        WatchHintKey = hintKey;
    }

    [ObservableProperty] public partial AvatarImageItem Avatar { get; private set; }

    [ObservableProperty] public partial Infrastructure.Appearance.RoleNicknameAppearance Nickname { get; private set; }

    internal void SetProfileSession(ProfileSession? profile)
    {
        Avatar = profile?.GetAvatar(_source.UserId) ?? new AvatarImageItem();
        Nickname = profile?.GetNickname(_source.UserId) ?? new Infrastructure.Appearance.RoleNicknameAppearance();
    }

    public string DisplayName => _source.DisplayName;

    public string Initials => DisplayNameInitials.FromDisplayName(DisplayName);

    private VoiceMicrophoneState? ProjectedMicrophoneState => LocalMicrophoneState ??
        (_source.MicState == "unknown" && _source.PublishedSources?.Contains("microphone", StringComparer.Ordinal) == true
            ? VoiceMicrophoneState.Published
            : null);

    private string EffectiveMicState => ProjectedMicrophoneState switch
    {
        VoiceMicrophoneState.Open or VoiceMicrophoneState.Published => "active",
        VoiceMicrophoneState.Muted or VoiceMicrophoneState.PushToTalkWaiting => "muted",
        VoiceMicrophoneState.Restricted or VoiceMicrophoneState.NotPublished => "unpublished",
        VoiceMicrophoneState.Unknown => "unknown",
        _ => _source.MicState
    };

    public bool IsMicrophoneActive => !IsDeafened && EffectiveMicState == "active";
    public bool IsMicrophoneMuted => IsDeafened || EffectiveMicState == "muted";

    public bool IsMicrophoneUnavailable =>
        !IsDeafened && !IsConnecting && EffectiveMicState is "unpublished" or "unknown";

    public bool IsCameraOnly => IsLive && !HasScreenStream;

    public bool IsLive =>
        _liveOverride ?? _source.PublishedSources?.Any(item => item is "camera" or "screen_share") == true;

    public TextValue MicrophoneStateText =>
        TextValue.Resource(IsConnecting ? "UiConnecting" :
            IsDeafened ? "VoiceMicState_Muted" :
            ProjectedMicrophoneState is { } state ? $"VoiceMicState_{state}" :
            VoiceMicrophonePresentation.ResourceKey(_source.MicState));

    internal void RefreshPresentationText()
    {
        foreach (var property in new[]
                 {
                     nameof(MicrophoneStateText), nameof(WatchLabel), nameof(WatchHint)
                 })
            OnPropertyChanged(property);
    }
}
