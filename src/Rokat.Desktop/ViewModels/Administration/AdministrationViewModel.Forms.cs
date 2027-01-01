using System.ComponentModel;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Keeps administration form validation, draft indicators and save commands in sync.</summary>
public sealed partial class AdministrationViewModel
{
    [Flags]
    private enum FormChanges
    {
        None = 0,
        General = 1,
        Connection = 2,
        Media = 4,
        DataStorage = 8,
        Appearance = 16,
        Roles = 32,
        FileLimits = 64,
        Operations = 128,
        All = General | Connection | Media | DataStorage | Appearance | Roles | FileLimits | Operations
    }

    private int _formUpdateDepth;
    private FormChanges _pendingFormChanges;

    public bool HasUnsavedFormChanges => Sections.Any(section => section.IsEnabled && section.Id != "connection" &&
        HasUnsavedChangesForSection(section.Id));

    /// <summary>Indicates whether a server settings page has an editable draft.</summary>
    public bool HasUnsavedChangesForSection(string? id)
    {
        return id switch
        {
            "general" or "connection" or "media" or "dataRetention" =>
                SettingsDraftChanged(id),
            "runtimeSettings" or "forumLimits" => HasRuntimeDraft(id),
            "network" => NetworkSettings.HasChanges,
            AppearanceSection or AppearanceAccentsSection => HasAppearanceDraftChanges,
            "roles" => HasRoleDrafts,
            "fileLimits" => HasFileLimitChanges,
            "automod" => AutoModeration?.HasDraftChanges == true,
            "integrations" => HasRuntimeDraft(id) || CanManageIntegrations && BotIntegrations?.HasDraftChanges == true,
            _ => false
        };
    }

    private bool HasPasswordDraftChanges => CanManageServerPassword && SettingsLoaded("connection") &&
                                            _connectionPasswordLoaded &&
                                            (NewPassword.Length > 0 || RemovePassword || RevokeSessions);

    private bool HasAppearanceDraftChanges => _appearanceLoaded && (AppearanceDraft != _savedAppearance ||
                                                                    _bannerContent is not null || _removeBanner ||
                                                                    _hasBannerCropDraft || _coverContent is not null ||
                                                                    _removeCover || _hasCoverCropDraft ||
                                                                    NormalizedCoverColor != _savedCoverColor);

    /// <summary>Clears editable state and password drafts when the current profile loses administration access.</summary>
    internal void DiscardFormDraftsForAccessLoss()
    {
        UpdateFormDrafts(() =>
        {
            _settingsPages.Clear();
            _startChannelLoaded = false;
            _serverAboutLoaded = _connectionPasswordLoaded = false;
            _appearanceLoaded = false;
            _appearanceVersion = _serverAboutVersion =
                _afkVersion = _qualityVersion = 0;
            ClearRuntimeSettings();
            _publishedAppearance = null;
            _savedName = string.Empty;
            _retention = AdministrationRetentionSnapshot.Default;
            _savedStartChannelId = null;
            _savedAfk = (false, string.Empty, 0);
            _savedMedia = (null, 0);
            _savedServerAbout = (string.Empty, string.Empty);
            _savedAppearance = (string.Empty, string.Empty);
            ClearBannerDraft();
            ClearCoverDraft();
            _savedCoverColor = CoverColorDraft = string.Empty;
            BannerPreview?.Clear();
            _fileLimits.Reset();
            _suppressRoleDraftCache = true;
            try
            {
                _roleWorkspace.Clear();
                CancelDeleteRole();
                Roles.Clear();
                SelectedRole = null;
                RoleName = RoleColor = string.Empty;
                RolePosition = 0;
                foreach (var permission in RolePermissions) permission.Allowed = false;
                RoleCount = 0;
            }
            finally
            {
                _suppressRoleDraftCache = false;
            }

            NameDraft = NewPassword = ConnectionLink = string.Empty;
            ConnectionLinksPanel?.Dispose();
            ConnectionLinksPanel = null;
            OnPropertyChanged(nameof(ConnectionLinksPanel));
            RemovePassword = RevokeSessions = false;
            RetentionDraft = _retention;
            SupportsSqliteCompaction = false;
            IsDiskSpaceLow = false;
            StartChannels.Clear();
            StartChannel = null;
            AfkEnabled = false;
            AfkName = string.Empty;
            AfkMinutes = 15;
            StreamPreset = null;
            MicrophoneBitrate = 256;
            ServerDescription = ServerRules = string.Empty;
            LightAccent = DarkAccent = "#E56333";
            MaximumFileMiB = FileQuotaMiB = 0;
            RefreshFormCommands();
        });
    }

    internal static bool IsWholeNumber(decimal value, int minimum)
    {
        return value >= minimum && value <= int.MaxValue && decimal.Truncate(value) == value;
    }

    private void SetFormSaved(string messageKey, FormChanges changes = FormChanges.All)
    {
        if (_savingSectionId is null)
        {
            StatusIsError = false;
            Status = TextValue.Resource(messageKey);
        }

        RefreshFormCommands(changes);
    }

    private void UpdateFormDrafts(Action update)
    {
        _formUpdateDepth++;
        try
        {
            update();
        }
        finally
        {
            if (--_formUpdateDepth == 0 && _pendingFormChanges != FormChanges.None)
            {
                var changes = _pendingFormChanges;
                _pendingFormChanges = FormChanges.None;
                RefreshFormCommands(changes);
            }
        }
    }

    private void RefreshFormCommands(FormChanges changes = FormChanges.All)
    {
        if (_formUpdateDepth > 0)
        {
            _pendingFormChanges |= changes;
            return;
        }

        OnPropertyChanged(nameof(HasUnsavedFormChanges));
        if ((changes & FormChanges.General) != 0)
            NotifyFormProperties(nameof(CanSaveName), nameof(CanSaveStartChannel), nameof(IsGeneralNameInvalid),
                nameof(GeneralNameHint));

        if ((changes & FormChanges.Connection) != 0)
            NotifyFormProperties(nameof(CanSavePassword), nameof(PasswordDraftHint));

        if ((changes & FormChanges.Media) != 0)
            NotifyFormProperties(nameof(CanSaveAfk), nameof(ShowAfkOptions), nameof(IsAfkDraftValid),
                nameof(CanSaveMediaQuality), nameof(CanSaveRuntimeSettings));
        if ((changes & FormChanges.DataStorage) != 0)
        {
            NotifyFormProperties(nameof(CanSaveDataStorage), nameof(IsMessageRetentionDisabled),
                nameof(IsUserRetentionDisabled), nameof(IsAvatarRetentionDisabled),
                nameof(IsNetworkRetentionReduced), nameof(NetworkRetentionReductionText));
            CompactSqliteCommand.NotifyCanExecuteChanged();
        }

        if ((changes & FormChanges.Appearance) != 0)
        {
            NotifyFormProperties(nameof(CanPublishAppearance), nameof(CanEditServerBanner), nameof(CanEditServerCover));
            EditServerBannerCommand.NotifyCanExecuteChanged();
            EditServerCoverCommand.NotifyCanExecuteChanged();
            RefreshAppearancePreview();
        }

        if ((changes & FormChanges.Roles) != 0)
        {
            NotifyFormProperties(nameof(CanSaveRole), nameof(RoleEditorTitle),
                nameof(RoleDraftHint), nameof(ShowRoleEditorHint), nameof(RoleNameRequired), nameof(HasInvalidRoleColor),
                nameof(HasRoleDrafts));
            RefreshRolePresentation();
        }

        if ((changes & FormChanges.FileLimits) != 0)
            NotifyFormProperties(nameof(CanSaveFileSettings), nameof(FileLimitsHint));
        if ((changes & FormChanges.Operations) != 0)
        {
            OnPropertyChanged(nameof(CanExportMetrics));
            ExportMetricsCommand.NotifyCanExecuteChanged();
            PreviousStorageCommand.NotifyCanExecuteChanged();
            NextStorageCommand.NotifyCanExecuteChanged();
            RequestStorageCleanupCommand.NotifyCanExecuteChanged();
            ConfirmStorageCleanupCommand.NotifyCanExecuteChanged();
            RequestMessageCleanupCommand.NotifyCanExecuteChanged();
            ConfirmMessageCleanupCommand.NotifyCanExecuteChanged();
        }

        RefreshSectionCommands();
    }

    private void NotifyFormProperties(params string[] names)
    {
        foreach (var name in names) OnPropertyChanged(name);
    }

    partial void OnIsBusyChanged(bool value)
    {
        RefreshFormCommands();
        AuditPanel?.SetBusy(value);
        AuditPanel?.SetCanEdit(HasAdministrationAccess && !value && Client.CanOpenSection("audit"));
        BansPanel?.SetBusy(value);
        BansPanel?.SetCanEdit(HasAdministrationAccess && !value && Client.CanOpenSection("bans"));
    }

    partial void OnHasAdministrationAccessChanged(bool value)
    {
        if (!value)
        {
            LogsPanel?.RefreshAccess();
            DiscardFormDraftsForAccessLoss();
            _loadedSections.Clear();
        }

        RefreshFormCommands();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(BannerPreview):
                RefreshAppearanceArtwork();
                break;
            case nameof(ChartPeriod):
                RefreshServerCharts();
                break;
            case nameof(CoverColorDraft) or nameof(LightAccent) or nameof(DarkAccent):
                RefreshFormCommands(FormChanges.Appearance);
                break;
            case nameof(NameDraft) or nameof(StartChannel) or nameof(ServerDescription) or nameof(ServerRules):
                RefreshFormCommands(FormChanges.General);
                break;
            case nameof(NewPassword):
                RefreshFormCommands(FormChanges.Connection);
                OnPropertyChanged(nameof(ShowPasswordNetworkWarning));
                break;
            case nameof(RemovePassword):
                RefreshFormCommands(FormChanges.Connection);
                OnPropertyChanged(nameof(ShowPasswordNetworkWarning));
                OnPropertyChanged(nameof(PasswordNetworkWarning));
                break;
            case nameof(ShowPasswordNetworkWarning):
                OnPropertyChanged(nameof(ShowPasswordVisibilityHelp));
                break;
            case nameof(PasswordRequired):
                OnPropertyChanged(nameof(PublicLinkHelp));
                OnPropertyChanged(nameof(ShowPasswordNetworkWarning));
                break;
            case nameof(RevokeSessions):
                RefreshFormCommands(FormChanges.Connection);
                break;
            case nameof(RetentionDays) or nameof(UserRetentionDays) or nameof(AvatarRetentionDays)
                or nameof(LogRetentionDays) or nameof(ServiceRetentionDays) or nameof(MinimumFreeDiskPercent)
                or nameof(DeviceHistoryRetentionDays) or nameof(NetworkRetentionDays)
                or nameof(SupportsSqliteCompaction):
                RefreshFormCommands(FormChanges.DataStorage);
                break;
            case nameof(AfkEnabled) or nameof(AfkName) or nameof(AfkMinutes) or nameof(StreamPreset)
                or nameof(MicrophoneBitrate):
                RefreshFormCommands(FormChanges.Media);
                break;
            case nameof(MaximumVoiceParticipantsPerRoom) or nameof(MaximumActiveVoiceRooms)
                or nameof(MaximumActiveVoicePeers) or nameof(MaximumActiveForumTopics) or nameof(DefaultBotTimeZone):
                OnPropertyChanged(nameof(HasRuntimeSettingsError));
                OnPropertyChanged(nameof(CanSaveRuntimeSettings));
                RefreshFormCommands(FormChanges.Media);
                break;
            case nameof(RoleName) or nameof(RolePosition) or nameof(RoleColor):
                RefreshFormCommands(FormChanges.Roles);
                break;
            case nameof(MaximumFileMiB) or nameof(FileQuotaMiB):
                RefreshFormCommands(FormChanges.FileLimits);
                break;
            case nameof(ServerName):
                OnPropertyChanged(nameof(PublicLinkHelp));
                break;
            case nameof(MessageCleanupDays):
                CancelMessageCleanup();
                break;
        }

        base.OnPropertyChanged(e);
    }
}
