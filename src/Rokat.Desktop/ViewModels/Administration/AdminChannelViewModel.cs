using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lucide.Avalonia;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Administration;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Controls.Administration;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;
using Serilog;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Edits one channel and retains unsaved role permission drafts within the current profile workspace.</summary>
public sealed partial class AdminChannelViewModel : ObservableObject, IAdministrationEditor
{
    private readonly AdministrationClient _client;
    internal ProfileChannelEditorContext? ProfileEditor { get; init; }
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Guid? _channelId;
    private Guid? _initialParentId;
    private readonly ChannelType _type;
    private readonly bool _announcementCreation;
    private readonly ChannelPermissionWorkspace _access = new();
    private ManagedChannelDto? _channel;
    private CreateChannelRequest? _pendingCreation;
    private string? _announcementSource;
    private bool _archiveRefreshRequired;
    private bool _refreshingChannel;
    private readonly HashSet<string> _draftConflicts = [];
    private int _maximumMicrophoneBitrate;
    private int _maximumVoiceParticipantsPerRoom;
    private int _voiceRoomCapacity;
    private bool _bitrateRejected;
    private bool _iconChoicesLoaded;
    private bool _loadFailed;
    private bool _disposed;

    public AdminChannelViewModel(AdministrationClient client, Guid? channelId, ChannelType type, ILogger logger,
        bool accessOnly = false, bool announcementCreation = false, Guid? initialParentId = null)
    {
        _client = client;
        _channelId = channelId;
        _initialParentId = channelId is null && ChannelEditingPolicy.CanChooseParent(type, false) ? initialParentId : null;
        _type = type;
        _announcementCreation = announcementCreation;
        _logger = logger;
        AccessOnly = accessOnly;
        foreach (var permission in ChannelPermissionCatalog.ForChannel(type))
        {
            var rule = new ChannelPermissionRule(permission);
            rule.PropertyChanged += OnRuleChanged;
            Rules.Add(rule);
        }

        BuildPermissionGroups();
    }

    [ObservableProperty] public partial string Name { get; set; } = string.Empty;
    [ObservableProperty] public partial string? IconKey { get; set; }
    [ObservableProperty] public partial string IconSearchText { get; set; } = string.Empty;
    [ObservableProperty] public partial IReadOnlyList<ChannelIconChoice> FilteredIcons { get; private set; } = [];
    [ObservableProperty] public partial bool IsIconPickerOpen { get; set; }
    [ObservableProperty] public partial int? Position { get; set; }
    [ObservableProperty] public partial ChannelParentOption? Parent { get; set; }
    [ObservableProperty] public partial RoleDto? SelectedRole { get; set; }
    [ObservableProperty] public partial int? ParticipantLimit { get; set; } = 0;
    [ObservableProperty] public partial IReadOnlyList<int> MicrophoneBitrates { get; private set; } = [];
    [ObservableProperty] public partial int? SelectedMicrophoneBitrate { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial bool IsReady { get; private set; }
    [ObservableProperty] public partial bool IsVoiceReady { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActionConfirmationVisible))]
    public partial bool IsArchiveConfirmationVisible { get; private set; }
    [ObservableProperty] public partial TextValue Status { get; private set; } = string.Empty;

    public ObservableCollection<ChannelParentOption> Parents { get; } = [];
    public ObservableCollection<RoleDto> Roles { get; } = [];
    public ObservableCollection<ChannelPermissionRule> Rules { get; } = [];
    public bool IsExisting => _channelId is not null || _channel is not null;
    public Guid? ChannelId => _channel?.Id ?? _channelId;
    private bool IsVoice => _type == ChannelType.Voice;
    private bool IsCategory => _type == ChannelType.Category;
    private bool IsAnnouncement => _channel?.IsAnnouncement ?? _announcementCreation;
    public bool ShowAnnouncementCreationHelp => _announcementCreation && !IsExisting;
    public TextValue AnnouncementHelp => string.IsNullOrWhiteSpace(_announcementSource)
        ? TextValue.Resource("ChannelAnnouncementCreateHelp")
        : TextValue.Resource("ChannelAnnouncementReplace", _announcementSource);
    public LucideIconKind HeaderIconKind => IsAnnouncement ? LucideIconKind.Megaphone : IconPreviewKind;
    public LucideIconKind DefaultIconKind => _channel?.IsAfk == true
        ? LucideIconKind.Moon
        : IsAnnouncement
            ? LucideIconKind.Megaphone
            : _type switch
            {
                ChannelType.Voice => LucideIconKind.Volume2,
                ChannelType.Category => LucideIconKind.Folder,
                ChannelType.Forum or ChannelType.ForumPost => LucideIconKind.MessagesSquare,
                _ => LucideIconKind.Hash
            };
    public LucideIconKind IconPreviewKind =>
        ChannelIconCatalog.TryGetKind(IconKey, out var kind) ? kind : DefaultIconKind;
    public bool HasCustomIcon => ChannelIconCatalog.TryGetKind(IconKey, out _);
    public TextValue IconDisplayName => HasCustomIcon
        ? TextValue.Raw(ChannelIconCatalog.FormatDisplayName(IconKey))
        : TextValue.Resource("ChannelIconDefault");
    public bool HasNoIconMatches => _iconChoicesLoaded && FilteredIcons.Count == 0;
    public bool IsTemporary => (_channel?.IsTemporary ?? ProfileEditor?.Channel?.IsTemporary) == true;
    public bool ShowPosition => !IsTemporary;

    private bool OwnsTemporaryRoom => IsTemporary && ProfileEditor is not null &&
                                      (_channel?.TemporaryOwnerId ?? ProfileEditor.Channel?.TemporaryOwnerId) ==
                                      ProfileEditor.UserId;

    public bool AccessOnly { get; }

    public bool ShowBasics => !AccessOnly && (ProfileEditor is not null
        ? ChannelEditingPolicy.CanEditBasics(ProfileEditor.Permissions, _channel?.IsAfk == true, OwnsTemporaryRoom)
        : _client.CanOpenSection("channels"));

    private bool CanManageAccess => ProfileEditor is not null
        ? ChannelEditingPolicy.CanEditAccess(ProfileEditor.Permissions, _channel?.IsAfk == true, OwnsTemporaryRoom)
        : _client.CanOpenSection("channelAccess");

    public bool ShowAccess => CanManageAccess;

    public bool ShowArchive => !IsCreating && ShowBasics && _channel is { IsAfk: false, IsTemporary: false } &&
                               (!IsVoice || IsArchived);
    public bool ShowVoiceSettings => IsVoice && ShowBasics;
    public bool HasParent => ChannelEditingPolicy.CanChooseParent(_type, IsTemporary);
    public bool IsArchived => _channel?.IsArchived == true;
    public bool CanEdit => IsReady && !IsBusy;
    public bool CanEditVoice => CanEdit && ShowBasics && IsVoiceReady;
    public bool CanEditAccess => CanEdit && ShowAccess && IsAccessReady && SelectedRole is not null;
    public bool IsNameMissing => string.IsNullOrWhiteSpace(Name);
    public bool HasPositionError => Position is not >= 0;
    public int EffectiveVoiceParticipantLimit => Math.Min(_maximumVoiceParticipantsPerRoom, _voiceRoomCapacity);
    public TextValue VoiceParticipantLimitHelp => ParticipantLimit is null or < 0
        ? TextValue.Resource("ChannelAdminUxParticipantInvalid")
        : EffectiveVoiceParticipantLimit <= 0
            ? TextValue.Resource("VoiceParticipantsUnknown")
            : TextValue.Resource(ParticipantLimitExceedsServerMaximum
                ? "VoiceParticipantLimitServerCaps" : "VoiceParticipantsServerLimit", EffectiveVoiceParticipantLimit);
    public bool ParticipantLimitExceedsServerMaximum => EffectiveVoiceParticipantLimit > 0 &&
        ParticipantLimit > EffectiveVoiceParticipantLimit;
    public bool HasParticipantLimitError => ParticipantLimit is null or < 0 ||
        ParticipantLimitExceedsServerMaximum && ParticipantLimit != _channel?.MaxParticipants;
    // Zero inherits the server limit. The API represents this choice with null.
    private int? RequestedParticipantLimit => ParticipantLimit == 0 ? null : ParticipantLimit;

    private Guid? OriginalParentId => _channel is null ? _initialParentId : _channel.ParentId;

    public bool HasBasicChanges => ShowBasics && (Name.Trim() != (_channel?.Name ?? string.Empty) ||
                                   Position != (_channel?.Position ?? 0) ||
                                   (HasParent ? Parent?.Id : null) != OriginalParentId ||
                                   IconKey != _channel?.IconKey);

    // A lowered server limit leaves the selection empty without changing the channel on open.
    private int? SavedMicrophoneBitrate => _channel is null
        ? MediaQualityPolicy.EffectiveMicrophoneBitrate(MediaQualityPolicy.DefaultMicrophoneBitrateKbps, _maximumMicrophoneBitrate)
        : MicrophoneBitrates.Contains(_channel.MicrophoneBitrateKbps) ? _channel.MicrophoneBitrateKbps : null;

    public bool NeedsMicrophoneBitrate => IsVoiceReady && SelectedMicrophoneBitrate is null;

    public bool HasVoiceChanges => ShowVoiceSettings && (_bitrateRejected || IsVoiceReady &&
        (ParticipantLimit != (_channel?.MaxParticipants ?? 0) || SelectedMicrophoneBitrate != SavedMicrophoneBitrate));

    public bool HasPermissionDrafts => _access.DraftCount > 0;
    public bool HasUnsavedChanges => HasBasicChanges || HasVoiceChanges || HasPermissionDrafts;

    internal Func<bool> CaptureEditGuard()
    {
        var fields = (Name, Position, Parent?.Id, IconKey, ParticipantLimit, SelectedMicrophoneBitrate);
        var access = _access.InitialRules() ?? [];
        return () => fields == (Name, Position, Parent?.Id, IconKey, ParticipantLimit, SelectedMicrophoneBitrate) &&
            access.SequenceEqual(_access.InitialRules() ?? []);
    }

    private string NamePromptKey => _type == ChannelType.Category
        ? "ChannelAdminCategoryNamePlaceholder" : "ChannelAdminUxNamePlaceholder";
    public TextValue NamePlaceholder => TextValue.Resource(NamePromptKey);

    public bool CanSave => CanEdit && !_archiveRefreshRequired && ShowBasics && !HasBasicConflict && Position is { } position &&
                           ChannelEditingPolicy.AreBasicsValid(Name, position) &&
                           (IsExisting || !ShowAccess || IsAccessReady) &&
                           (IsExisting || !IsVoice || IsVoiceReady && IsVoiceDraftValid) &&
                           (IsExisting || !_announcementCreation || _client.CanManageAnnouncements) &&
                           (!IsExisting || HasBasicChanges);

    private bool IsVoiceDraftValid => !HasParticipantLimitError &&
        ChannelEditingPolicy.IsVoiceDraftValid(RequestedParticipantLimit, SelectedMicrophoneBitrate, _maximumMicrophoneBitrate);

    private bool CanSaveVoice => CanEditVoice && !_archiveRefreshRequired && HasVoiceChanges && !HasVoiceConflict && IsVoiceDraftValid;

    public bool CanClearAccess => CanEditAccess && SelectedRole is { } role && _access.CanClear(role.Id, _channel?.Id);

    public bool CanSaveAll => CanEdit && !IsCreating && !_archiveRefreshRequired && HasUnsavedChanges &&
                              (!HasBasicChanges || CanSave) && (!HasVoiceChanges || CanSaveVoice) &&
                              (!HasPermissionDrafts || (IsAccessReady && CanManageAccess));

    public bool CanChangeArchive => CanEdit && ShowArchive;
    public bool CanRetryLoad => _loadFailed && !IsBusy && !IsReady;
    public bool CanLoadVoice => CanEdit && ShowVoiceSettings && !IsVoiceReady;
    public bool IsLoadingVoice => IsBusy && !IsVoiceReady;
    public bool ShowVoiceLoadFailure => !IsVoiceReady && !IsLoadingVoice;
    public bool CanClose => !IsBusy;

    public TextValue Title =>
        TextValue.Resource(IsExisting
            ? IsCategory ? "ChannelAdminCategorySettings" : "ContextAdminChannel"
            : _announcementCreation ? "ContextAdminCreateAnnouncement" : "ContextAdminCreate" + _type);

    private TextValue TypeName => TextValue.Resource(IsAnnouncement ? "ChannelAdminUxTypeAnnouncement" :
        "ChannelAdminUxType" + _type);
    public TextValue ChannelIdentity => IsNameMissing ? TypeName :
        TextValue.Resource("ChannelAdminUxIdentity", TextValue.Raw(Name.Trim()), TypeName);

    public TextValue IconLabel => TextValue.Resource(IsCategory ? "ChannelAdminCategoryIcon" : "ChannelIconTitle");
    public TextValue PositionHelp => TextValue.Resource(IsCategory ? "ChannelAdminCategoryPosition" : "ChannelAdminUxPositionHelp");
    public TextValue ArchivedTitle => TextValue.Resource(IsCategory ? "ChannelAdminCategoryArchivedTitle" : "ChannelAdminUxArchivedTitle");
    public TextValue ArchivedHelp => TextValue.Resource(IsCategory ? "ChannelAdminCategoryArchivedHelp" : "ChannelAdminUxArchivedHelp");
    public TextValue LoadFailed => TextValue.Resource(IsCategory ? "ChannelAdminCategoryLoadFailed" : "ChannelAdminUxLoadFailed");
    public TextValue AccessTitle => TextValue.Resource(IsCategory ? "ChannelCategoryAccess" : "ChannelAccess");
    public TextValue AccessHelp => TextValue.Resource(IsCategory ? "ChannelAdminCategoryAccessHelp" : "ChannelAdminUxAccessHelp");

    public TextValue ArchiveLabel =>
        TextValue.Resource(IsArchived ? "RestoreChannel" : "UiArchive");

    public LucideIconKind ArchiveIcon => IsArchived ? LucideIconKind.RotateCcw : LucideIconKind.Archive;

    public TextValue ArchiveConfirmationTitle =>
        TextValue.Resource(IsCategory ? "ChannelAdminCategoryConfirm" : "ChannelAdminUxConfirmArchive");

    public TextValue ArchiveConfirmationHelp =>
        TextValue.Resource(IsCategory ? "ChannelAdminCategoryConfirmHelp" :
            IsAnnouncement ? "ChannelAnnouncementArchiveHelp" : "ChannelAdminUxConfirmArchiveHelp");

    public TextValue ArchiveHelp => TextValue.Resource((_type, IsArchived) switch
    {
        (ChannelType.Voice, true) => "ChannelAdminRestoreVoiceHelp",
        (ChannelType.Category, true) => "ChannelAdminCategoryArchivedHelp",
        (_, true) => "ChannelAdminRestoreHelp",
        (ChannelType.Category, false) => "ChannelAdminUxArchiveCategoryHelp",
        _ => "ChannelAdminUxArchiveHelp"
    });

    public TextValue VoiceQualityHelp => TextValue.Resource(
        NeedsMicrophoneBitrate ? "ChannelAdminUxBitrateRequired" : "ChannelAdminUxVoiceQualityHelp", _maximumMicrophoneBitrate);

    public TextValue PermissionDraftHelp =>
        TextValue.Resource("ChannelAdminUxPermissionDrafts", _access.DraftCount);

    public bool HasStatus => !TextValue.IsEmpty(Status);
    public bool StatusIsError => Status.ResourceKey is "ChannelAdminUxFailed"
        or "ChannelCreationBitrateChanged" or "ChannelAdminUxVoiceUnavailable" or "ChannelAdminUxAccessUnavailable" or "ChannelAdminAccessCreateFailed"
        or "ChannelEditFieldConflict" or "ChannelEditReview" or "ChannelEditRoleUnavailable"
        or "ConnectionError_Timeout" or "ConnectionError_Unreachable"
        or "ChannelActionForbidden" or "AdminConflict";

    [RelayCommand]
    private void DismissStatus() => Status = string.Empty;

    internal UnsavedChangesPrompt UnsavedChanges { get; init; } = new();
    public TextValue? UnsavedSection => HasUnsavedChanges ? Title : null;
    public event EventHandler? CloseRequested;

    public Task InitializeAsync()
    {
        return RunAsync(LoadAsync);
    }

    private async Task LoadAsync()
    {
        if (ProfileEditor is not null)
        {
            await LoadProfileAsync(ProfileEditor);
            return;
        }

        var token = _lifetime.Token;
        var snapshot =
            await _client.ExecuteAsync(
                (api, address, session, ct) => api.GetAdministrationSnapshotAsync(address, session, ct), token);
        token.ThrowIfCancellationRequested();
        _channel = _channelId is { } id
            ? snapshot.Channels.FirstOrDefault(item => item.Id == id)
              ?? throw new InvalidOperationException("The channel is unavailable.")
            : null;
        AddTemporaryRoomRules();
        _announcementSource = snapshot.Channels.FirstOrDefault(item => item.IsAnnouncement)?.Name;
        _access.Overwrites = snapshot.Overwrites;
        _access.ClearDrafts();
        Name = _channel?.Name ?? string.Empty;
        IconKey = _channel?.IconKey;
        Position = _channel?.Position ?? 0;
        LoadParentOptions(snapshot.Channels.Where(item => item is { Type: ChannelType.Category, IsArchived: false })
            .Select(item => (item.Id, item.Name)));
        Roles.Clear();
        ApplyRules();
        IsReady = true;
        RefreshState();
        await LoadAdditionalSettingsAsync();
    }

    private async Task LoadProfileAsync(ProfileChannelEditorContext profile)
    {
        var source = profile.Channel;
        _channel = source is null
            ? null
            : new ManagedChannelDto(source.Id, source.Name, source.Type, source.CategoryId, source.Position,
                source.IsArchived, source.Version, source.MaxParticipants, source.MicrophoneBitrateKbps, source.IsAfk,
                source.IsTemporary, source.TemporaryOwnerId, source.IsAnnouncement, source.IconKey);
        AddTemporaryRoomRules();
        Name = _channel?.Name ?? string.Empty;
        IconKey = _channel?.IconKey;
        Position = _channel?.Position ?? 0;
        LoadParentOptions(profile.Channels.Where(item => item is { Type: ChannelType.Category, IsArchived: false })
            .Select(item => (item.Id, item.Name)));
        Roles.Clear();
        _access.ClearDrafts();
        ApplyRules();
        IsReady = true;
        RefreshState();
        await LoadAdditionalSettingsAsync();
    }

    private void LoadParentOptions(IEnumerable<(Guid Id, string Name)> categories)
    {
        Parents.Clear();
        Parents.Add(new ChannelParentOption(null, string.Empty));
        foreach (var category in categories)
            if (category.Id != _channelId) Parents.Add(new ChannelParentOption(category.Id, category.Name));
        if (_channel?.ParentId is { } parentId && Parents.All(item => item.Id != parentId))
            Parents.Add(new ChannelParentOption(parentId, string.Empty, true));
        var parent = Parents.FirstOrDefault(item => item.Id == OriginalParentId) ?? Parents[0];
        if (_channel is null) _initialParentId = parent.Id;
        Parent = parent;
    }

    private void AddTemporaryRoomRules()
    {
        if (!IsTemporary) return;
        foreach (var permission in ChannelPermissionCatalog.ForChannel(ChannelType.Text)
                     .Where(permission => Rules.All(rule => rule.Permission != permission)))
        {
            var rule = new ChannelPermissionRule(permission);
            rule.PropertyChanged += OnRuleChanged;
            Rules.Add(rule);
        }

        BuildPermissionGroups();
    }

    /// <summary>Refreshes the server ceiling without replacing the channel draft or its saved baseline.</summary>
    internal void UpdateVoiceCapacity(int maximumParticipants, int capacity)
    {
        if (_disposed || !IsVoice || !IsVoiceReady ||
            (_maximumVoiceParticipantsPerRoom == maximumParticipants && _voiceRoomCapacity == capacity)) return;
        _maximumVoiceParticipantsPerRoom = maximumParticipants;
        _voiceRoomCapacity = capacity;
        RefreshState();
    }

    private async Task LoadVoiceAsync()
    {
        if (_channel is not { } channel)
        {
            var server = await _client.Api.GetServerInfoAsync(_client.Address, _lifetime.Token);
            _lifetime.Token.ThrowIfCancellationRequested();
            if (server.MediaQuality?.MaximumMicrophoneBitrateKbps is not { } ceiling ||
                !MediaQualityPolicy.IsMicrophoneBitrate(ceiling))
                throw new InvalidOperationException("The server did not provide a valid microphone bitrate limit.");

            _maximumVoiceParticipantsPerRoom = server.MaximumVoiceParticipantsPerRoom;
            _voiceRoomCapacity = server.VoiceRoomCapacity;

            // An updated ceiling must not silently replace the user's choice or reset the capacity.
            var firstLoad = _maximumMicrophoneBitrate == 0;
            SetMicrophonePresets(ceiling);
            SelectedMicrophoneBitrate = firstLoad ? SavedMicrophoneBitrate : null;
            IsVoiceReady = true;
            return;
        }

        int maximumMicrophoneBitrate;
        if (ProfileEditor is { } profile)
        {
            var settings = await profile.Api.GetVoiceChannelSettingsAsync(profile.Address, profile.ReadToken(), channel.Id,
                _lifetime.Token);
            _maximumVoiceParticipantsPerRoom = settings.MaximumVoiceParticipantsPerRoom;
            _voiceRoomCapacity = settings.VoiceRoomCapacity;
            maximumMicrophoneBitrate = settings.MaximumMicrophoneBitrateKbps;
        }
        else
        {
            var state = await _client.ExecuteAsync((api, address, session, ct) =>
                api.GetAdminVoiceStateAsync(address, session, channel.Id, ct), _lifetime.Token);
            _maximumVoiceParticipantsPerRoom = state.MaximumVoiceParticipantsPerRoom;
            _voiceRoomCapacity = state.VoiceRoomCapacity;
            maximumMicrophoneBitrate = state.MaximumMicrophoneBitrateKbps;
        }
        _lifetime.Token.ThrowIfCancellationRequested();
        SetMicrophonePresets(maximumMicrophoneBitrate);
        if (!_bitrateRejected) ParticipantLimit = channel.MaxParticipants ?? 0;
        SelectedMicrophoneBitrate = _bitrateRejected ? null : SavedMicrophoneBitrate;
        IsVoiceReady = true;
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (!_refreshingChannel && e.PropertyName is { } property)
            _draftConflicts.Remove(property);
        switch (e.PropertyName)
        {
            case nameof(SelectedMicrophoneBitrate):
                if (SelectedMicrophoneBitrate.HasValue) _bitrateRejected = false;
                DraftChanged();
                break;
            case nameof(Name) or nameof(Position) or nameof(Parent) or nameof(ParticipantLimit):
                DraftChanged();
                break;
            case nameof(IconKey):
                OnPropertyChanged(nameof(HasCustomIcon));
                OnPropertyChanged(nameof(IconDisplayName));
                OnPropertyChanged(nameof(IconPreviewKind));
                DraftChanged();
                break;
            case nameof(IconSearchText):
                if (_iconChoicesLoaded) RefreshFilteredIcons();
                break;
            case nameof(IsBusy) or nameof(IsReady) or nameof(IsVoiceReady)
                or nameof(IsAccessReady):
                RefreshState();
                break;
            case nameof(Status):
                OnPropertyChanged(nameof(HasStatus));
                OnPropertyChanged(nameof(StatusIsError));
                break;
            case nameof(SelectedRole):
                ApplyRules();
                DraftChanged();
                break;
        }

        base.OnPropertyChanged(e);
    }

    partial void OnIsIconPickerOpenChanged(bool value)
    {
        if (!value) return;
        _iconChoicesLoaded = true;
        RefreshFilteredIcons();
    }

    private void RefreshFilteredIcons()
    {
        var term = ChannelIconCatalog.NormalizeSearchText(IconSearchText);
        FilteredIcons = string.IsNullOrEmpty(term)
            ? ChannelIconCatalog.Choices
            : (ChannelIconChoice[])[.. ChannelIconCatalog.Choices
                .Where(choice => choice.SearchName.Contains(term, StringComparison.Ordinal))];
        OnPropertyChanged(nameof(HasNoIconMatches));
    }

    [RelayCommand]
    private void SelectIcon(ChannelIconChoice? choice)
    {
        if (choice is null) return;
        IconKey = choice.Key;
        IsIconPickerOpen = false;
    }

    [RelayCommand]
    private void ResetIcon()
    {
        IconKey = null;
        IsIconPickerOpen = false;
    }

    private void DraftChanged()
    {
        if (!IsBusy)
            Status = _draftConflicts.Count > 0 ? FieldConflict : string.Empty;
        RefreshState();
    }

    private void ApplyRules() => _access.Apply(SelectedRole?.Id, _channel?.Id, Rules);

    private void OnRuleChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_access.IsApplying || args.PropertyName != nameof(ChannelPermissionRule.Mode) ||
            SelectedRole is not { } role) return;
        _access.Record(role.Id, _channel?.Id, Rules);
        DraftChanged();
    }

    [RelayCommand(CanExecute = nameof(CanSaveAll))]
    private Task SaveAllAsync()
    {
        if (!CanSaveAll) return Task.CompletedTask;
        return RunAsync(async () =>
        {
            try
            {
                await SaveAllCoreAsync();
            }
            catch (Exception error) when (!_lifetime.IsCancellationRequested && NeedsChannelRefresh(error))
            {
                await ReconcileUpdateAsync(error);
            }
        }, saving: true);
    }

    private async Task SaveAllCoreAsync()
    {
        if (_channel is not { } channel) return;
        var detailsChanged = HasBasicChanges;
        var request = new UpdateChannelRequest(Guid.NewGuid(), channel.Id,
            detailsChanged ? Name.Trim() : channel.Name,
            detailsChanged && HasParent ? Parent?.Id : channel.ParentId,
            detailsChanged ? Position!.Value : channel.Position, channel.Version,
            detailsChanged && IconKey != channel.IconKey ? new ChannelIconUpdateDto(IconKey) : null)
        {
            VoiceSettings = HasVoiceChanges
                ? new ChannelVoiceUpdateDto(RequestedParticipantLimit, SelectedMicrophoneBitrate!.Value)
                : null,
            OverwriteChanges = _access.Changes()
        };
        var result = ProfileEditor is { } profile
            ? await profile.Api.UpdateChannelAsync(profile.Address, profile.ReadToken(), request, _lifetime.Token)
            : await _client.ExecuteAsync((api, address, session, ct) =>
                api.UpdateAdminChannelAsync(address, session, request, ct), _lifetime.Token);
        _lifetime.Token.ThrowIfCancellationRequested();

        if (result.Channel.Id != channel.Id || result.Channel.Version < channel.Version ||
            request.VoiceSettings is { } voice && (result.Channel.MaxParticipants != voice.MaxParticipants ||
                result.Channel.MicrophoneBitrateKbps != voice.MicrophoneBitrateKbps))
            throw new AppApiException(AppApiError.InvalidResponse);
        _access.AcceptUpdate(channel.Id, result.UpdatedOverwrites);
        _channel = result.Channel;
        Name = result.Channel.Name;
        IconKey = result.Channel.IconKey;
        ApplyRules();
        Status = TextValue.Resource("UiChangesSaved");
    }

    [RelayCommand(CanExecute = nameof(CanRetryLoad))]
    private Task RetryLoadAsync()
    {
        return RunAsync(LoadAsync);
    }

    [RelayCommand(CanExecute = nameof(CanLoadVoice))]
    private Task RetryVoiceAsync()
    {
        return RunAsync(LoadVoiceAsync);
    }

    private async Task CreateCoreAsync()
    {
        if (Position is not { } position || position < 0)
            throw new InvalidOperationException("Enter a valid channel position before saving.");
        var rules = _access.InitialRules();
        var draft = new CreateChannelRequest(Guid.Empty, Name.Trim(), _type,
            HasParent ? Parent?.Id : null, position, IconKey)
        {
            InitialVoiceSettings = IsVoice
                ? new InitialVoiceSettingsDto(RequestedParticipantLimit, SelectedMicrophoneBitrate!.Value)
                : null
        };
        if (_pendingCreation is null ||
            _pendingCreation with { RequestId = Guid.Empty, InitialOverwrites = null } != draft ||
            !(_pendingCreation.InitialOverwrites ?? []).SequenceEqual(rules ?? []))
            _pendingCreation = draft with { RequestId = Guid.NewGuid(), InitialOverwrites = rules };
        var request = _pendingCreation;
        var result = _announcementCreation
            ? await _client.ExecuteAsync((api, address, session, ct) =>
                api.CreateAnnouncementChannelAsync(address, session, request, ct), _lifetime.Token)
            : ProfileEditor is not null
                ? await ProfileEditor.Api.CreateChannelAsync(ProfileEditor.Address, ProfileEditor.ReadToken(),
                    request, _lifetime.Token)
                : await _client.ExecuteAsync((api, address, session, ct) => api.CreateAdminChannelAsync(address,
                    session, request, ct), _lifetime.Token);
        _pendingCreation = null;
        _channel = result.Channel;
        _access.AcceptCreation(result.Channel.Id, request.InitialOverwrites);
        ApplyRules();
        Name = result.Channel.Name;
        IconKey = result.Channel.IconKey;
        RefreshState();
        Status = TextValue.Resource(_type == ChannelType.Category
            ? "ChannelAdminCategoryCreated" : "AdminAuditChannelCreated");
    }

    [RelayCommand(CanExecute = nameof(CanChangeArchive))]
    private async Task ArchiveAsync()
    {
        if (!CanChangeArchive || IsDeleteConfirmationVisible) return;
        if (IsArchived) await ChangeArchiveAsync();
        else IsArchiveConfirmationVisible = true;
    }

    [RelayCommand(CanExecute = nameof(CanChangeArchive))]
    private Task ConfirmArchiveAsync()
    {
        return CanChangeArchive && IsArchiveConfirmationVisible ? ChangeArchiveAsync() : Task.CompletedTask;
    }

    [RelayCommand]
    private void CancelArchive()
    {
        IsArchiveConfirmationVisible = false;
    }

    private Task ChangeArchiveAsync()
    {
        return RunAsync(async () =>
        {
            if (_channel is not { } channel) return;
            if (_archiveRefreshRequired)
            {
                await RefreshChannelAsync();
                return;
            }
            var restoring = channel.IsArchived;
            ChannelMutationResult result;
            try
            {
                result = ProfileEditor is not null
                ? restoring
                    ? await ProfileEditor.Api.RestoreChannelAsync(ProfileEditor.Address, ProfileEditor.ReadToken(),
                        new RestoreChannelRequest(Guid.NewGuid(), channel.Id, channel.Version), _lifetime.Token)
                    : await ProfileEditor.Api.ArchiveChannelAsync(ProfileEditor.Address, ProfileEditor.ReadToken(),
                        new ArchiveChannelRequest(Guid.NewGuid(), channel.Id, channel.Version), _lifetime.Token)
                : restoring
                    ? await _client.ExecuteAsync((api, address, session, ct) => api.RestoreAdminChannelAsync(address,
                        session,
                        new RestoreChannelRequest(Guid.NewGuid(), channel.Id, channel.Version), ct), _lifetime.Token)
                    : await _client.ExecuteAsync((api, address, session, ct) => api.ArchiveAdminChannelAsync(address,
                        session,
                        new ArchiveChannelRequest(Guid.NewGuid(), channel.Id, channel.Version), ct), _lifetime.Token);
            }
            catch (Exception error) when (NeedsChannelRefresh(error) && !_lifetime.IsCancellationRequested)
            {
                _archiveRefreshRequired = true;
                try
                {
                    await RefreshChannelAsync();
                }
                catch (Exception refreshError) when (!_lifetime.IsCancellationRequested)
                {
                    _logger.WriteSafeFailure(refreshError, "AdminChannelArchiveRefresh");
                }
                throw;
            }
            _channel = result.Channel;
            IsArchiveConfirmationVisible = false;
            Status = TextValue.Resource(IsCategory
                ? restoring ? "ChannelAdminCategoryRestored" : "ChannelAdminCategoryArchived"
                : restoring ? "AdminAuditChannelRestored" : "AdminAuditChannelArchived");
        });
    }

    private void SetMicrophonePresets(int maximumBitrate)
    {
        _maximumMicrophoneBitrate = maximumBitrate;
        MicrophoneBitrates = [.. MediaQualityPolicy.MicrophoneBitratesKbps.Where(value => value <= maximumBitrate)];
    }

    [RelayCommand(CanExecute = nameof(CanClearAccess))]
    private void ClearAccess()
    {
        if (!CanClearAccess || SelectedRole is not { } role) return;
        _access.InheritAll(role.Id, _channel?.Id);
        ApplyRules();
        DraftChanged();
    }

    [RelayCommand(CanExecute = nameof(CanClose))]
    private void Close() => UnsavedChanges.RequestClose(UnsavedSection, this,
        () => CloseRequested?.Invoke(this, EventArgs.Empty));

    internal void RefreshState()
    {
        foreach (var property in new[]
                 {
                     nameof(IsExisting), nameof(ShowVoiceSettings), nameof(IsArchived), nameof(CanEdit),
                     nameof(IsTemporary), nameof(ShowPosition), nameof(HasParent), nameof(ShowAccess),
                     nameof(ShowBasics), nameof(DefaultIconKind), nameof(IconPreviewKind),
                     nameof(ShowAnnouncementCreationHelp), nameof(AnnouncementHelp), nameof(HeaderIconKind),
                     nameof(ShowArchive), nameof(ShowDelete), nameof(ShowChannelActions), nameof(CanDelete),
                     nameof(ArchiveHelp), nameof(ArchiveIcon), nameof(ShowActionDivider),
                     nameof(DeleteLabel), nameof(DeleteHelp), nameof(DeleteConfirmationTitle),
                     nameof(ArchiveConfirmationTitle), nameof(ArchiveConfirmationHelp),
                     nameof(CanEditVoice), nameof(CanEditAccess),
                     nameof(IsNameMissing), nameof(HasPositionError), nameof(HasParticipantLimitError),
                     nameof(VoiceParticipantLimitHelp), nameof(EffectiveVoiceParticipantLimit),
                     nameof(ParticipantLimitExceedsServerMaximum),
                     nameof(HasBasicChanges), nameof(HasVoiceChanges), nameof(CanSave),
                     nameof(HasPermissionDrafts),
                     nameof(HasUnsavedChanges), nameof(CanSaveAll), nameof(Title),
                     nameof(ChannelIdentity), nameof(ArchiveLabel), nameof(VoiceQualityHelp), nameof(NeedsMicrophoneBitrate),
                     nameof(PermissionDraftHelp), nameof(AccessSummary), nameof(CanRetryLoad), nameof(CanLoadVoice),
                     nameof(ShowAccessToggle), nameof(ShowAccessPane), nameof(CanLoadAccess),
                     nameof(IsLoadingVoice), nameof(ShowVoiceLoadFailure)
                 })
            OnPropertyChanged(property);
        SaveAllCommand.NotifyCanExecuteChanged();
        CreateCommand.NotifyCanExecuteChanged();
        RetryAccessCommand.NotifyCanExecuteChanged();
        ClearAccessCommand.NotifyCanExecuteChanged();

        ArchiveCommand.NotifyCanExecuteChanged();
        ConfirmArchiveCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        ConfirmDeleteCommand.NotifyCanExecuteChanged();
        RetryLoadCommand.NotifyCanExecuteChanged();
        RetryVoiceCommand.NotifyCanExecuteChanged();
        CloseCommand.NotifyCanExecuteChanged();
    }

    private async Task RunAsync(Func<Task> action, bool saving = false)
    {
        if (_disposed || IsBusy || _lifetime.IsCancellationRequested) return;
        IsBusy = true;
        Status = string.Empty;
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (AppApiException error) when (IsVoice && error.ServerCode == "MediaQualityExceeded")
        {
            _bitrateRejected = IsExisting;
            IsVoiceReady = false;
            Status = TextValue.Resource("ChannelCreationBitrateChanged");
            try
            {
                await LoadOptionalSettingsAsync(LoadVoiceAsync, "AdminChannelVoiceLoad", "ChannelAdminUxVoiceUnavailable");
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
            }
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "AdminChannelAction");
            if (!IsReady) _loadFailed = true;
            if (!_lifetime.IsCancellationRequested)
                Status = TextValue.Resource(saving || !IsExisting && HasPermissionDrafts
                    ? ChannelActionFailure(exception) : "ChannelAdminUxFailed");
        }
        finally
        {
            IsBusy = false;
            RefreshState();
        }
    }

    private static string ChannelActionFailure(Exception error) => error switch
    {
        AppApiException { Code: AppApiError.Timeout } => "ConnectionError_Timeout",
        AppApiException { Code: AppApiError.Unreachable } => "ConnectionError_Unreachable",
        AppApiException { ServerCode: ApiErrorCodes.OverwriteInvalid }
            => "ChannelAdminAccessCreateFailed",
        AppApiException { StatusCode: 403 } => "ChannelActionForbidden",
        AppApiException { StatusCode: 409 } => "AdminConflict",
        _ => "ChannelAdminUxFailed"
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnsavedChanges.CancelFor(this);
        foreach (var rule in Rules) rule.PropertyChanged -= OnRuleChanged;
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}
