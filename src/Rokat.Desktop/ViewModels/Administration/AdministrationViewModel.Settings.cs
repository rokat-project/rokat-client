using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Edits server access, media policy, retention and published appearance.</summary>
public sealed partial class AdministrationViewModel
{
    private static readonly System.Buffers.SearchValues<char> HexDigits = System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");
    private long _appearanceVersion, _serverAboutVersion, _afkVersion, _qualityVersion;
    private ServerAppearanceDto? _publishedAppearance;
    private bool _appearanceLoaded;
    private bool _serverAboutLoaded, _connectionPasswordLoaded;
    private readonly HashSet<string> _settingsPages = [];

    private bool SettingsLoaded(string section)
    {
        return _settingsPages.Contains(section) && Client.CanOpenSection(section);
    }

    private string _savedName = string.Empty;
    private AdministrationRetentionSnapshot _retention = AdministrationRetentionSnapshot.Default;
    private Guid? _savedStartChannelId;
    private (bool Enabled, string Name, int Minutes) _savedAfk;
    private (ScreenSharePresetDto? Preset, int Bitrate) _savedMedia;
    private (string Description, string Rules) _savedServerAbout;
    private RuntimeValues _savedRuntimeSettings;
    private readonly HashSet<string> _runtimeConflicts = [];
    private long _runtimeSettingsVersion;
    private bool _runtimeSettingsLoaded;
    private int _runtimeRoomCapacity;
    private int _runtimeVoiceRoomsCapacity = 128;
    private int _runtimeVoicePeersCapacity = 512;
    private int _activeVoiceRooms;
    private int _activeVoicePeers;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRetryRuntimeSettings), nameof(ShowRuntimeStatus))]
    [NotifyCanExecuteChangedFor(nameof(RetryRuntimeSettingsCommand))]
    public partial bool IsRuntimeSettingsLoading { get; private set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowRuntimeStatus))]
    public partial bool RuntimeSettingsLoadFailed { get; private set; }
    private bool _incomingWebhooksEnabled;
    private string? _incomingWebhookOrigin;
    private (string Light, string Dark) _savedAppearance;
    [ObservableProperty] public partial string NameDraft { get; set; } = string.Empty;
    [ObservableProperty] public partial string NewPassword { get; set; } = string.Empty;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyConnectionLinkCommand))]
    public partial string ConnectionLink { get; private set; } = string.Empty;
    [ObservableProperty] public partial bool RemovePassword { get; set; }
    [ObservableProperty] public partial bool RevokeSessions { get; set; }
    [ObservableProperty] public partial decimal RetentionDays { get; set; }
    [ObservableProperty] public partial decimal UserRetentionDays { get; set; }
    [ObservableProperty] public partial decimal AvatarRetentionDays { get; set; }
    [ObservableProperty] public partial decimal LogRetentionDays { get; set; } = 30;
    [ObservableProperty] public partial decimal ServiceRetentionDays { get; set; } = 1;
    [ObservableProperty] public partial decimal MinimumFreeDiskPercent { get; set; } = 10;
    [ObservableProperty] public partial decimal DeviceHistoryRetentionDays { get; set; } = 90;
    [ObservableProperty] public partial decimal NetworkRetentionDays { get; set; } = 30;
    [ObservableProperty] public partial bool SupportsSqliteCompaction { get; private set; }
    [ObservableProperty] public partial bool IsDiskSpaceLow { get; private set; }
    [ObservableProperty] public partial AdministrationChannelOption? StartChannel { get; set; }
    [ObservableProperty] public partial bool AfkEnabled { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasAfkNameError))]
    public partial string AfkName { get; set; } = string.Empty;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SelectedAfkMinutes)), NotifyPropertyChangedFor(nameof(AfkDuration))]
    public partial int AfkMinutes { get; private set; } = 15;
    [ObservableProperty] public partial ScreenSharePresetDto? StreamPreset { get; set; }
    [ObservableProperty] public partial int MicrophoneBitrate { get; set; } = 256;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasRuntimeParticipantsError))]
    public partial decimal? MaximumVoiceParticipantsPerRoom { get; set; } = 16;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasRuntimeRoomsError))]
    public partial decimal? MaximumActiveVoiceRooms { get; set; } = 128;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasRuntimePeersError))]
    public partial decimal? MaximumActiveVoicePeers { get; set; } = 512;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasRuntimeForumTopicsError))]
    public partial decimal? MaximumActiveForumTopics { get; set; } = 1000;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasRuntimeTimeZoneError))]
    public partial string DefaultBotTimeZone { get; set; } = "UTC";
    [ObservableProperty] public partial string ServerDescription { get; set; } = string.Empty;
    [ObservableProperty] public partial string ServerRules { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string LightAccent { get; set; } = "#E56333";

    [ObservableProperty]
    public partial string DarkAccent { get; set; } = "#E56333";

    public ObservableCollection<AdministrationChannelOption> StartChannels { get; } = [];
    public IReadOnlyList<ScreenSharePresetDto> StreamPresets => MediaQualityPolicy.ScreenSharePresets;
    public IReadOnlyList<int> MicrophoneBitrates => MediaQualityPolicy.MicrophoneBitratesKbps;
    public IReadOnlyList<int> AfkMinuteOptions { get; } = [5, 10, 15, 30, 60];

    private bool HasServerNameDraftChanges => CanManageServerSettings && NameDraft.Trim() != _savedName.Trim();

    public bool CanSaveName => CanEdit && SettingsLoaded("general") && HasServerNameDraftChanges &&
                               NameDraft.Trim().Length is > 0 and <= ServerAppearanceLimits.NameLength;

    private bool CanSaveServerAbout => CanEdit && CanManageServerAbout && SettingsLoaded("general") &&
                                       _serverAboutLoaded &&
                                       _publishedAppearance is not null &&
                                       ServerDescription.Trim().Length <= ServerAppearanceLimits.DescriptionLength &&
                                       ServerRules.Trim().Length <= ServerAppearanceLimits.RulesLength &&
                                       HasServerAboutDraftChanges;

    public bool CanSavePassword => CanEdit && CanManageServerPassword && SettingsLoaded("connection") &&
                                   _connectionPasswordLoaded &&
                                   (RemovePassword
                                       ? PasswordRequired || RevokeSessions
                                       : !string.IsNullOrWhiteSpace(NewPassword) &&
                                         NewPassword.Length is >= 8 and <= 256);

    private AdministrationRetentionSnapshot RetentionDraft
    {
        get => new(RetentionDays, UserRetentionDays, AvatarRetentionDays, LogRetentionDays,
            ServiceRetentionDays, MinimumFreeDiskPercent, DeviceHistoryRetentionDays, NetworkRetentionDays);
        set => (RetentionDays, UserRetentionDays, AvatarRetentionDays, LogRetentionDays,
            ServiceRetentionDays, MinimumFreeDiskPercent, DeviceHistoryRetentionDays, NetworkRetentionDays) = value;
    }

    public bool CanSaveDataStorage => CanEdit && SettingsLoaded("dataRetention") &&
                                      IsWholeNumber(RetentionDays, 0) && RetentionDays <= 36500 &&
                                      IsWholeNumber(UserRetentionDays, 0) && UserRetentionDays <= 36500 &&
                                      IsWholeNumber(AvatarRetentionDays, 0) &&
                                      IsWholeNumber(LogRetentionDays, 1) && IsWholeNumber(ServiceRetentionDays, 1) &&
                                      IsWholeNumber(MinimumFreeDiskPercent, 1) && MinimumFreeDiskPercent <= 99 &&
                                      IsWholeNumber(DeviceHistoryRetentionDays, 1) &&
                                      IsWholeNumber(NetworkRetentionDays, 1) && NetworkRetentionDays <= 36500;

    public bool IsMessageRetentionDisabled => RetentionDays == 0;
    public bool IsUserRetentionDisabled => UserRetentionDays == 0;
    public bool IsAvatarRetentionDisabled => AvatarRetentionDays == 0;
    public bool ShowPasswordNetworkWarning =>
        RemovePassword && PasswordRequired && (Client.VisibilityWithoutPassword is not null || Client.SupportsNetwork) ||
        !RemovePassword && !PasswordRequired && !string.IsNullOrWhiteSpace(NewPassword) &&
        Client.VisibilityWithoutPassword is { Recommendations: true } or { Publication: true };

    public TextValue PasswordNetworkWarning => TextValue.Resource(!RemovePassword ? "AdminPasswordSetNetworkWarning" :
        Client.VisibilityWithoutPassword switch
        {
            { Recommendations: true, Publication: true } => "AdminPasswordRemoveBoth",
            { Recommendations: true } => "AdminPasswordRemoveRecommendations",
            { Publication: true } => "AdminPasswordRemovePublication",
            not null => "AdminPasswordRemoveNeither",
            null => "AdminPasswordRemoveNetworkWarning"
        });
    public bool IsNetworkRetentionReduced => NetworkRetentionDays < _retention.NetworkRetentionDays;
    public string NetworkRetentionReductionText => string.Format(System.Globalization.CultureInfo.CurrentCulture, Strings.Get("AdminNetworkRetentionReduction"),
        _retention.NetworkRetentionDays, NetworkRetentionDays);

    public bool CanSaveStartChannel => CanEdit && CanManageChannels && _startChannelLoaded &&
                                       StartChannel is not null &&
                                       StartChannel.Id != _savedStartChannelId;

    public bool ShowAfkOptions => AfkEnabled || (SettingsLoaded("media") &&
                                                 (AfkName.Trim(), AfkMinutes) != (_savedAfk.Name, _savedAfk.Minutes));

    // Other clients can save a custom timeout. Keep it until the user selects a listed value.
    public int? SelectedAfkMinutes
    {
        get => AfkMinuteOptions.Contains(AfkMinutes) ? AfkMinutes : null;
        set
        {
            if (value is { } minutes && AfkMinuteOptions.Contains(minutes)) AfkMinutes = minutes;
        }
    }

    public bool HasAfkNameError => AfkName.Trim().Length is 0 or > 128;
    public TextValue? AfkDuration => AfkMinutes >= 60
        ? TextValue.Resource("AdminAfkDuration", AfkMinutes / 60, AfkMinutes % 60) : null;
    public bool IsAfkDraftValid => !HasAfkNameError && AfkMinutes > 0;

    public bool CanSaveAfk => CanEdit && SettingsLoaded("media") && IsAfkDraftValid &&
                              (AfkEnabled, AfkName.Trim(), AfkMinutes) != _savedAfk;

    public bool CanSaveMediaQuality => CanEdit && SettingsLoaded("media") && StreamPreset is not null &&
                                       MicrophoneBitrates.Contains(MicrophoneBitrate) &&
                                       (StreamPreset, MicrophoneBitrate) != _savedMedia;

    public int RuntimeVoiceRoomCapacity => _runtimeRoomCapacity;
    public int RuntimeVoiceRoomsCapacity => _runtimeVoiceRoomsCapacity;
    public int RuntimeVoicePeersCapacity => _runtimeVoicePeersCapacity;
    public TextValue RuntimeRoomsLimitHelp => TextValue.Resource("AdminRuntimeRoomsUsage", _runtimeVoiceRoomsCapacity);
    public TextValue RuntimePeersLimitHelp => TextValue.Resource("AdminRuntimePeersUsage", _runtimeVoicePeersCapacity);
    public int RuntimeActiveVoiceRooms => _activeVoiceRooms;
    public int RuntimeActiveVoicePeers => _activeVoicePeers;
    public TextValue RuntimeActiveVoiceRoomsText => TextValue.Resource("AdminRuntimeRoomsActive", _activeVoiceRooms);
    public TextValue RuntimeActiveVoicePeersText => TextValue.Resource("AdminRuntimePeersActive", _activeVoicePeers);
    public bool IncomingWebhooksEnabled => _incomingWebhooksEnabled;
    public string? IncomingWebhookOrigin => _incomingWebhookOrigin;
    public bool HasRuntimeSettings => _runtimeSettingsLoaded;
    public bool CanRetryRuntimeSettings => CanManageServerSettings && !IsRuntimeSettingsLoading;
    public TextValue RuntimeParticipantsHelp => TextValue.Resource("AdminRuntimeParticipantsHelp", _runtimeRoomCapacity);
    public bool HasRuntimeParticipantsError => MaximumVoiceParticipantsPerRoom is not { } value ||
        !IsWholeNumber(value, 2) || value > _runtimeRoomCapacity;
    public bool HasRuntimeRoomsError => MaximumActiveVoiceRooms is not { } value ||
        !IsWholeNumber(value, 1) || value > _runtimeVoiceRoomsCapacity;
    public bool HasRuntimePeersError => MaximumActiveVoicePeers is not { } value ||
        !IsWholeNumber(value, 1) || value > _runtimeVoicePeersCapacity;
    public bool HasRuntimeForumTopicsError => MaximumActiveForumTopics is not { } value ||
        !IsWholeNumber(value, 1) || value > 100_000;
    public bool HasRuntimeTimeZoneError => !IsBotTimeZoneValid(DefaultBotTimeZone);
    public bool HasRuntimeSettingsError => _runtimeSettingsLoaded && SelectedSection?.Id switch
    {
        "runtimeSettings" => HasRuntimeParticipantsError || HasRuntimeRoomsError || HasRuntimePeersError,
        "forumLimits" => HasRuntimeForumTopicsError,
        "integrations" => ShowBotDefaults && HasRuntimeTimeZoneError,
        _ => false
    };
    public bool CanSaveRuntimeSettings => CanEdit && !HasRuntimeSettingsError && !ShowRuntimeConflict &&
        HasRuntimeDraft(SelectedSection?.Id) && (ShowVoiceLimits || ShowForumLimits || ShowBotDefaults);
    private readonly record struct RuntimeValues(decimal? Participants, decimal? Rooms, decimal? Peers,
        decimal? ForumTopics, string TimeZone);

    private RuntimeValues RuntimeDraft =>
        new(MaximumVoiceParticipantsPerRoom, MaximumActiveVoiceRooms, MaximumActiveVoicePeers,
            MaximumActiveForumTopics, DefaultBotTimeZone.Trim());

    // The server uses one revision and one complete request for all three editors.
    private RuntimeValues RuntimeDraftFor(string? section) => section switch
    {
        "runtimeSettings" => _savedRuntimeSettings with
        {
            Participants = MaximumVoiceParticipantsPerRoom,
            Rooms = MaximumActiveVoiceRooms,
            Peers = MaximumActiveVoicePeers
        },
        "forumLimits" => _savedRuntimeSettings with { ForumTopics = MaximumActiveForumTopics },
        "integrations" => _savedRuntimeSettings with { TimeZone = DefaultBotTimeZone.Trim() },
        _ => _savedRuntimeSettings
    };

    private bool HasRuntimeDraft(string? section) => CanManageServerSettings && _runtimeSettingsLoaded &&
        RuntimeDraftFor(section) != _savedRuntimeSettings;

    public bool ShowVoiceLimits => CanManageServerSettings && SelectedSection?.Id == "runtimeSettings";
    public bool ShowForumLimits => CanManageServerSettings && SelectedSection?.Id == "forumLimits";
    public bool ShowIntegrationSettings => CanManageServerSettings && SelectedSection?.Id == "integrations" &&
                                           (!CanManageIntegrations || BotIntegrations?.ShowEditorBack != true);
    public bool ShowBotDefaults => ShowIntegrationSettings && !_webhookTab;
    public bool ShowWebhookStatus => ShowIntegrationSettings && _webhookTab;
    public bool RuntimeSettingsConflictDetected => SelectedSection is { } section && _runtimeConflicts.Contains(section.Id);
    public bool ShowRuntimeConflict => RuntimeSettingsConflictDetected && (ShowVoiceLimits || ShowForumLimits || ShowBotDefaults);
    public bool ShowRuntimeStatus => IsRuntimeSettingsLoading || RuntimeSettingsLoadFailed || ShowRuntimeConflict;

    private void NotifyRuntimePage() => NotifyFormProperties(nameof(ShowVoiceLimits), nameof(ShowForumLimits),
        nameof(ShowIntegrationSettings), nameof(ShowBotDefaults), nameof(ShowWebhookStatus),
        nameof(RuntimeSettingsConflictDetected), nameof(ShowRuntimeConflict), nameof(ShowRuntimeStatus),
        nameof(HasRuntimeSettingsError), nameof(CanSaveRuntimeSettings));

    private static bool IsBotTimeZoneValid(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 128) return false;
        try { _ = TimeZoneInfo.FindSystemTimeZoneById(value.Trim()); return true; }
        catch (TimeZoneNotFoundException) { return false; }
        catch (InvalidTimeZoneException) { return false; }
    }

    private Task LoadRuntimeSettingsAsync(bool preserveDrafts)
    {
        if (preserveDrafts && _runtimeSettingsLoaded && RuntimeDraft != _savedRuntimeSettings)
            return Task.CompletedTask;
        var resetCurrent = !preserveDrafts && (ShowVoiceLimits || ShowForumLimits || ShowBotDefaults);
        return ReadRuntimeSettingsAsync(resetCurrent ? SelectedSection?.Id : null);
    }

    private async Task ReadRuntimeSettingsAsync(string? resolvedSection, bool keepCurrent = false)
    {
        if (!CanManageServerSettings) return;
        IsRuntimeSettingsLoading = true;
        RuntimeSettingsLoadFailed = false;
        try
        {
            var settings = await Client.ExecuteAsync((api, address, token, ct) =>
                api.GetAdminRuntimeSettingsAsync(address, token, ct), _lifetime.Token);
            if (_lifetime.IsCancellationRequested || !CanManageServerSettings) return;
            UpdateFormDrafts(() => ApplyRuntimeSettings(settings, resolvedSection, keepCurrent));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { throw; }
        catch
        {
            RuntimeSettingsLoadFailed = true;
            throw;
        }
        finally { IsRuntimeSettingsLoading = false; }
    }

    [RelayCommand(CanExecute = nameof(CanRetryRuntimeSettings))]
    private Task RetryRuntimeSettingsAsync() => RunAsync(() => ReadRuntimeSettingsAsync(resolvedSection: null));

    private void ApplyRuntimeSettings(AdminRuntimeSettingsDto settings, string? section, bool keepCurrent = false)
    {
        var baseline = _savedRuntimeSettings;
        var draft = RuntimeDraft;
        if (section is not null) _runtimeConflicts.Remove(section);
        // A refresh of another tab may have changed a field we are editing. Keep the draft
        // and require a decision on that tab before writing against the newer revision.
        T Merge<T>(string owner, T before, T local, T remote)
        {
            var equality = EqualityComparer<T>.Default;
            if (!_runtimeSettingsLoaded || equality.Equals(local, before) || owner == section && !keepCurrent)
                return remote;
            if (owner != section && !equality.Equals(before, remote) && !equality.Equals(local, remote))
                _runtimeConflicts.Add(owner);
            return local;
        }
        _runtimeSettingsVersion = settings.Version;
        _runtimeRoomCapacity = settings.VoiceRoomCapacity;
        _activeVoiceRooms = settings.ActiveVoiceRooms;
        _activeVoicePeers = settings.ActiveVoicePeers;
        _runtimeVoiceRoomsCapacity = settings.VoiceRoomsCapacity;
        _runtimeVoicePeersCapacity = settings.VoicePeersCapacity;
        _incomingWebhooksEnabled = settings.IncomingWebhooksEnabled;
        _incomingWebhookOrigin = settings.IncomingWebhookOrigin;
        _savedRuntimeSettings = new(settings.MaximumVoiceParticipantsPerRoom, settings.MaximumActiveVoiceRooms,
            settings.MaximumActiveVoicePeers, settings.MaximumActiveForumTopics, settings.DefaultBotTimeZone);
        MaximumVoiceParticipantsPerRoom = Merge("runtimeSettings", baseline.Participants, draft.Participants,
            _savedRuntimeSettings.Participants);
        MaximumActiveVoiceRooms = Merge("runtimeSettings", baseline.Rooms, draft.Rooms, _savedRuntimeSettings.Rooms);
        MaximumActiveVoicePeers = Merge("runtimeSettings", baseline.Peers, draft.Peers, _savedRuntimeSettings.Peers);
        MaximumActiveForumTopics = Merge("forumLimits", baseline.ForumTopics, draft.ForumTopics,
            _savedRuntimeSettings.ForumTopics);
        DefaultBotTimeZone = Merge("integrations", baseline.TimeZone, draft.TimeZone, _savedRuntimeSettings.TimeZone);
        _runtimeSettingsLoaded = true;
        RuntimeSettingsLoadFailed = false;
        _runtimeConflicts.RemoveWhere(id => !HasRuntimeDraft(id));
        NotifyRuntimePage();
        NotifyFormProperties(nameof(RuntimeVoiceRoomCapacity), nameof(RuntimeActiveVoiceRooms),
            nameof(RuntimeActiveVoiceRoomsText), nameof(RuntimeActiveVoicePeersText),
            nameof(RuntimeVoiceRoomsCapacity), nameof(RuntimeVoicePeersCapacity), nameof(RuntimeRoomsLimitHelp),
            nameof(RuntimePeersLimitHelp), nameof(RuntimeParticipantsHelp),
            nameof(HasRuntimeParticipantsError), nameof(HasRuntimeRoomsError), nameof(HasRuntimePeersError),
            nameof(HasRuntimeForumTopicsError), nameof(HasRuntimeTimeZoneError),
            nameof(RuntimeActiveVoicePeers),
            nameof(IncomingWebhooksEnabled), nameof(IncomingWebhookOrigin),
            nameof(HasRuntimeSettings));
        RefreshFormCommands(FormChanges.Media);
    }

    private async Task SaveRuntimeSettingsCoreAsync()
    {
        var section = SelectedSection!.Id;
        var draft = RuntimeDraftFor(section);
        if (!HasRuntimeDraft(section) || HasRuntimeSettingsError || RuntimeSettingsConflictDetected ||
            draft.Participants is not { } participants || draft.Rooms is not { } rooms ||
            draft.Peers is not { } peers || draft.ForumTopics is not { } topics)
            throw new InvalidOperationException("The live settings draft is incomplete.");
        try
        {
            var result = await Client.ExecuteAsync((api, address, token, ct) => api.UpdateAdminRuntimeSettingsAsync(address,
                token, new UpdateAdminRuntimeSettingsRequest(Guid.NewGuid(), _runtimeSettingsVersion,
                    (int)participants, (int)rooms, (int)peers, (int)topics, draft.TimeZone), ct), _lifetime.Token);
            if (_lifetime.IsCancellationRequested || !CanManageServerSettings) return;
            UpdateFormDrafts(() => ApplyRuntimeSettings(result, section));
            SetFormSaved("AdminRuntimeSettingsSaved");
        }
        catch (AppApiException exception) when (exception.StatusCode == 409 || exception.ServerCode == "Conflict")
        {
            _runtimeConflicts.Add(section);
            NotifyRuntimePage();
            throw;
        }
    }

    [RelayCommand]
    private Task ReloadRuntimeSettingsKeepDraftAsync() => ResolveRuntimeConflictAsync(keepDraft: true);

    [RelayCommand]
    private Task ReloadRuntimeSettingsDiscardDraftAsync() => ResolveRuntimeConflictAsync(keepDraft: false);

    private Task ResolveRuntimeConflictAsync(bool keepDraft)
    {
        if (!ShowRuntimeConflict || !CanEdit) return Task.CompletedTask;
        return RunAsync(async () =>
        {
            await ReadRuntimeSettingsAsync(SelectedSection?.Id, keepDraft);
            Status = TextValue.Resource(keepDraft ? "AdminRuntimeConflictKeptDraft" : "AdminRuntimeConflictDiscardedDraft");
        });
    }

    public bool CanPublishAppearance => CanEdit && Client.CanOpenSection("appearance") && _appearanceLoaded &&
                                        IsAccentColor(LightAccent) && IsAccentColor(DarkAccent) &&
                                        (NormalizedCoverColor.Length == 0 || IsAccentColor(CoverColorDraft)) &&
                                        HasAppearanceDraftChanges;


    public TextValue PasswordDraftHint => TextValue.Resource(RemovePassword
        ? "AdminFormsUxPasswordRemovalHint"
        : NewPassword.Length > 0 && (string.IsNullOrWhiteSpace(NewPassword) || NewPassword.Length is < 8 or > 256)
            ? "AdminFormsUxPasswordLength"
            : "AdminFormsUxPasswordHint");

    private (string Description, string Rules) ServerAboutDraft =>
        (ServerDescription.Trim(), ServerRules.Trim());

    private bool HasServerAboutDraftChanges => CanManageServerAbout && SettingsLoaded("general") &&
                                               _serverAboutLoaded &&
                                               ServerAboutDraft != _savedServerAbout;

    private (string Light, string Dark) AppearanceDraft =>
        (LightAccent.Trim().ToUpperInvariant(), DarkAccent.Trim().ToUpperInvariant());

    private bool SettingsDraftChanged(string section)
    {
        return SettingsLoaded(section) && section switch
        {
            "general" => HasServerNameDraftChanges || HasServerAboutDraftChanges ||
                         HasStartChannelDraftChanges,
            "connection" => HasPasswordDraftChanges,
            "media" => (AfkEnabled, AfkName.Trim(), AfkMinutes) != _savedAfk ||
                       (StreamPreset, MicrophoneBitrate) != _savedMedia,
            "dataRetention" => RetentionDraft != _retention,
            _ => false
        };
    }

    private bool NeedsPageSettingsLoad => SelectedSection?.Id switch
    {
        "integrations" => CanManageServerSettings && !_runtimeSettingsLoaded && !RuntimeSettingsLoadFailed ||
                          CanManageIntegrations && BotIntegrations is null or
                          { IntegrationsLoaded: false, ShowInitialIntegrationLoadError: false, IsBusy: false },
        "general" => !SettingsLoaded("general") || (CanManageServerAbout && !_serverAboutLoaded) ||
                     (CanManageChannels && !_startChannelLoaded),
        "connection" => !SettingsLoaded("connection") || (CanManageServerPassword && !_connectionPasswordLoaded) ||
                        (CanManageConnectionLinks && ConnectionLinksPanel?.IsInitialized != true),
        _ => false
    };

    private void ClearRuntimeSettings()
    {
        _runtimeSettingsLoaded = false;
        _runtimeSettingsVersion = 0;
        _savedRuntimeSettings = default;
        _runtimeConflicts.Clear();
        RuntimeSettingsLoadFailed = false;
        _runtimeRoomCapacity = _runtimeVoiceRoomsCapacity = _runtimeVoicePeersCapacity = 0;
        _activeVoiceRooms = _activeVoicePeers = 0;
        _incomingWebhooksEnabled = false;
        _incomingWebhookOrigin = null;
        MaximumVoiceParticipantsPerRoom = MaximumActiveVoiceRooms = MaximumActiveVoicePeers = MaximumActiveForumTopics = null;
        DefaultBotTimeZone = string.Empty;
        NotifyFormProperties(nameof(HasRuntimeSettings), nameof(IncomingWebhooksEnabled), nameof(IncomingWebhookOrigin));
        NotifyRuntimePage();
    }

    private void DiscardRestrictedPageDrafts()
    {
        UpdateFormDrafts(() =>
        {
            if (!CanManageServerSettings && (_runtimeSettingsLoaded || RuntimeSettingsLoadFailed))
                ClearRuntimeSettings();

            if (!CanManageServerAbout && _serverAboutLoaded)
            {
                _serverAboutLoaded = false;
                (ServerDescription, ServerRules) = _savedServerAbout;
            }

            if (!CanManageChannels && _startChannelLoaded)
            {
                _startChannelLoaded = false;
                StartChannels.Clear();
                StartChannel = null;
            }

            if (!CanManageServerPassword && _connectionPasswordLoaded)
            {
                _connectionPasswordLoaded = false;
                NewPassword = string.Empty;
                RemovePassword = RevokeSessions = false;
            }

            if (!CanManageConnectionLinks && ConnectionLinksPanel is { } links)
            {
                links.Dispose();
                ConnectionLinksPanel = null;
                OnPropertyChanged(nameof(ConnectionLinksPanel));
            }

            if (!CanManageConnectionLinks) ConnectionLink = string.Empty;
        });
    }

    private async Task LoadSettingsAsync(bool preserveDrafts = false)
    {
        var section = SelectedSection?.Id ?? "";
        if (!Client.CanOpenSection(section)) return;
        switch (section)
        {
            case "network":
                if (!Client.HasFullAccess) return;
                if (preserveDrafts && NetworkSettings.HasSnapshot)
                    await NetworkSettings.RefreshUsageAsync(_lifetime.Token);
                else
                    await NetworkSettings.LoadCommand.ExecuteAsync(_lifetime.Token);
                break;
            case "general":
                GetBannerPreview();
                var info = await Client.Api.GetServerInfoAsync(Client.Address, _lifetime.Token);
                UpdateFormDrafts(() =>
                {
                    ServerName = info.Name;
                    PasswordRequired = info.PasswordRequired;
                    if (!preserveDrafts || !SettingsLoaded("general")) _savedName = NameDraft = info.Name;
                    _settingsPages.Add("general");
                    RefreshFormCommands(FormChanges.General);
                });
                if (CanManageServerAbout && (!preserveDrafts || !_serverAboutLoaded))
                {
                    var about = await Client.ExecuteAsync(
                        (api, address, token, ct) => api.GetAdminAppearanceAsync(address, token, ct),
                        _lifetime.Token);
                    UpdateFormDrafts(() =>
                    {
                        _publishedAppearance = about;
                        _serverAboutVersion = about.Version;
                        ServerDescription = about.Description ?? string.Empty;
                        ServerRules = about.Rules ?? string.Empty;
                        _savedServerAbout = ServerAboutDraft;
                        _serverAboutLoaded = true;
                        RefreshFormCommands(FormChanges.General);
                    });
                }

                if (CanManageChannels && (!preserveDrafts || !_startChannelLoaded)) await LoadStartChannelAsync();

                // Artwork owns its cancellation and errors; loading it must not block editing general settings.
                _ = BannerPreview!.LoadAsync(Client.Address, info);
                break;
            case "dataRetention":
                var storage = await Client.ExecuteAsync(
                    (api, address, token, ct) => api.GetDataStorageSettingsAsync(address, token, ct), _lifetime.Token);
                if (!Client.CanOpenSection("dataRetention")) return;
                UpdateFormDrafts(() =>
                {
                    _settingsPages.Add(section);
                    ApplyDataStorageSettings(storage);
                });
                break;
            case "media":
                var afk = await Client.ExecuteAsync(
                    (api, address, token, ct) => api.GetAdminAfkSettingsAsync(address, token, ct), _lifetime.Token);
                var quality = await Client.ExecuteAsync(
                    (api, address, token, ct) => api.GetAdminMediaQualityAsync(address, token, ct), _lifetime.Token);
                UpdateFormDrafts(() =>
                {
                    _afkVersion = afk.Version;
                    AfkEnabled = afk.Enabled;
                    AfkName = afk.Name;
                    AfkMinutes = afk.TimeoutMinutes;
                    _qualityVersion = quality.Version;
                    StreamPreset = StreamPresets.First(value => value.Preset == quality.MaximumScreenSharePreset);
                    MicrophoneBitrate = quality.MaximumMicrophoneBitrateKbps;
                    _savedAfk = (AfkEnabled, AfkName.Trim(), AfkMinutes);
                    _savedMedia = (StreamPreset, MicrophoneBitrate);
                    _settingsPages.Add(section);
                    RefreshFormCommands(FormChanges.Media);
                });
                break;
        }
    }

    private async Task LoadConnectionAsync(bool preserveDrafts = false)
    {
        if (CanManageServerPassword && (!preserveDrafts || !_connectionPasswordLoaded))
        {
            var info = await Client.Api.GetServerInfoAsync(Client.Address, _lifetime.Token);
            UpdateFormDrafts(() =>
            {
                ServerName = info.Name;
                PasswordRequired = info.PasswordRequired;
                NewPassword = string.Empty;
                RemovePassword = RevokeSessions = false;
                _connectionPasswordLoaded = true;
                _settingsPages.Add("connection");
                RefreshFormCommands(FormChanges.Connection | FormChanges.General);
            });
        }

        _settingsPages.Add("connection");
        if (CanManageConnectionLinks)
        {
            var result = await Client.ExecuteAsync(
                (api, address, token, ct) => api.GetConnectionLinkAsync(address, token, ct), _lifetime.Token);
            if (_lifetime.IsCancellationRequested || !CanManageConnectionLinks) return;
            ConnectionLink = result.Link;
            var links = GetConnectionLinksPanel();
            if (!preserveDrafts || !links.IsInitialized) await links.InitializeAsync(ConnectionLink);
        }

        RefreshFormCommands(FormChanges.Connection);
    }

    private async Task LoadAppearanceAsync()
    {
        var bannerPreview = GetBannerPreview();
        var value = await Client.ExecuteAsync(
            (api, address, token, ct) => api.GetAdminAppearanceAsync(address, token, ct), _lifetime.Token);
        UpdateFormDrafts(() =>
        {
            _appearanceVersion = value.Version;
            _publishedAppearance = value;
            _savedBannerCrop = value.BannerCrop ?? new ProfileCropDto();
            _hasPublishedBanner = !string.IsNullOrEmpty(value.BannerUrl);
            ClearBannerDraft();
            _savedCoverCrop = value.CoverCrop ?? new ProfileCropDto();
            _savedCoverColor = CoverColorDraft = value.CoverColor ?? string.Empty;
            _hasPublishedCover = !string.IsNullOrEmpty(value.CoverUrl);
            ClearCoverDraft();
        });
        await bannerPreview.LoadAsync(Client.Address);
        UpdateFormDrafts(() =>
        {
            LightAccent = value.LightAccentColor;
            DarkAccent = value.DarkAccentColor;
            _savedAppearance = AppearanceDraft;
            _appearanceLoaded = true;
            RefreshFormCommands(FormChanges.Appearance);
        });
    }

    private async Task SaveNameCoreAsync()
    {
        await Client.ExecuteAsync((api, address, token, ct) => api.ChangeServerNameAsync(address, token,
            new ServerNameChangeRequest(Guid.NewGuid(), NameDraft.Trim()), ct), _lifetime.Token);
        ServerName = NameDraft.Trim();
        _savedName = ServerName;
        SetFormSaved("AdminFormsUxNameSaved");
    }

    private async Task SaveServerAboutCoreAsync()
    {
        var published = _publishedAppearance!;
        var version = _serverAboutVersion;
        var result = await Client.ExecuteAsync((api, address, token, ct) => api.PublishAdminAppearanceAsync(address,
            token, new ServerAppearancePublishRequest(Guid.NewGuid(), version, published.LightAccentColor,
                published.DarkAccentColor,
                ServerDescription.Trim(), ServerRules.Trim(), CoverColor: published.CoverColor), ct), _lifetime.Token);
        _publishedAppearance = result;
        _serverAboutVersion = result.Version;
        if (_appearanceLoaded && _appearanceVersion == version) _appearanceVersion = result.Version;
        ServerDescription = result.Description ?? string.Empty;
        ServerRules = result.Rules ?? string.Empty;
        _savedServerAbout = ServerAboutDraft;
        SetFormSaved("UiChangesSaved");
    }

    private async Task SavePasswordCoreAsync()
    {
        if (!RemovePassword && string.IsNullOrWhiteSpace(NewPassword))
            throw new ArgumentException("A new password is required.");
        await Client.ExecuteAsync((api, address, token, ct) => api.ChangeServerPasswordAsync(address, token,
                new ServerPasswordChangeRequest(Guid.NewGuid(), RemovePassword ? null : NewPassword, RevokeSessions),
                ct),
            _lifetime.Token);
        PasswordRequired = !RemovePassword;
        NetworkSettings.UpdatePasswordRequired(PasswordRequired);
        IsPasswordEditorOpen = false;
        NewPassword = string.Empty;
        RemovePassword = RevokeSessions = false;
        SetFormSaved("AdminFormsUxPasswordSaved");
    }

    private void ApplyDataStorageSettings(DataStorageSettingsDto value)
    {
        UpdateFormDrafts(() =>
        {
            _retention = AdministrationRetentionSnapshot.From(value);
            RetentionDraft = _retention;
            SupportsSqliteCompaction = value.SupportsSqliteCompaction;
            IsDiskSpaceLow = value.IsDiskSpaceLow;
            RefreshFormCommands(FormChanges.DataStorage);
        });
    }

    private async Task SaveDataStorageCoreAsync()
    {
        var request = RetentionDraft.CreateRequest();
        var result = await Client.ExecuteAsync((api, address, token, ct) =>
            api.UpdateDataStorageSettingsAsync(address, token, request, ct), _lifetime.Token);
        if (!Client.CanOpenSection("dataRetention")) return;
        ApplyDataStorageSettings(result);
        SetFormSaved("UiChangesSaved");
    }

    private async Task SaveStartChannelCoreAsync()
    {
        await Client.ExecuteAsync((api, address, token, ct) => api.ChangeStartTextChannelAsync(address, token,
            new ServerStartTextChannelChangeRequest(Guid.NewGuid(), StartChannel?.Id), ct), _lifetime.Token);
        _savedStartChannelId = StartChannel?.Id;
        SetFormSaved("AdminFormsUxStartChannelSaved");
    }

    private async Task SaveAfkCoreAsync()
    {
        var result = await Client.ExecuteAsync((api, address, token, ct) => api.UpdateAdminAfkSettingsAsync(address,
                token,
                new UpdateAfkSettingsRequest(Guid.NewGuid(), AfkEnabled, AfkName.Trim(), AfkMinutes, _afkVersion), ct),
            _lifetime.Token);
        _afkVersion = result.Version;
        _savedAfk = (AfkEnabled, AfkName.Trim(), AfkMinutes);
        SetFormSaved("AdminFormsUxAfkSaved");
    }

    private async Task SaveMediaQualityCoreAsync()
    {
        if (StreamPreset is null) return;
        var result = await Client.ExecuteAsync((api, address, token, ct) => api.UpdateAdminMediaQualityAsync(address,
            token,
            new UpdateServerMediaQualityRequest(Guid.NewGuid(), StreamPreset.Preset, MicrophoneBitrate,
                _qualityVersion), ct), _lifetime.Token);
        _qualityVersion = result.Version;
        _savedMedia = (StreamPreset, MicrophoneBitrate);
        SetFormSaved("AdminFormsUxMediaSaved");
    }

    private async Task PublishAppearanceCoreAsync()
    {
        var version = _appearanceVersion;
        var published = _publishedAppearance!;
        var result = await Client.ExecuteAsync((api, address, token, ct) => api.PublishAdminAppearanceAsync(address,
                token,
                new ServerAppearancePublishRequest(Guid.NewGuid(), version, LightAccent.Trim(), DarkAccent.Trim(),
                    published.Description,
                    published.Rules, _bannerContent, _removeBanner, _hasBannerCropDraft ? BannerDraftCrop : null,
                    _coverContent, _removeCover, _hasCoverCropDraft ? CoverDraftCrop : null,
                    NormalizedCoverColor.Length == 0 ? null : NormalizedCoverColor),
                ct),
            _lifetime.Token);
        _appearanceVersion = result.Version;
        _publishedAppearance = result;
        if (SettingsLoaded("general") && _serverAboutVersion == version) _serverAboutVersion = result.Version;
        _savedBannerCrop = result.BannerCrop ?? new ProfileCropDto();
        _hasPublishedBanner = !string.IsNullOrEmpty(result.BannerUrl);
        ClearBannerDraft();
        _savedCoverCrop = result.CoverCrop ?? new ProfileCropDto();
        _savedCoverColor = CoverColorDraft = result.CoverColor ?? string.Empty;
        _hasPublishedCover = !string.IsNullOrEmpty(result.CoverUrl);
        ClearCoverDraft();
        await GetBannerPreview().LoadAsync(Client.Address);
        _savedAppearance = AppearanceDraft;
        SetFormSaved("AdminFormsUxAppearanceSaved");
    }

    private static bool IsAccentColor(string value)
    {
        var color = value.Trim();
        return color.Length == 7 && color.StartsWith('#') && !color.AsSpan(1).ContainsAnyExcept(HexDigits);
    }
}
