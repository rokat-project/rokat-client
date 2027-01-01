using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Applies or resets section drafts through the shared administration action bar.</summary>
public sealed partial class AdministrationViewModel
{
    private string? _savingSectionId;
    private SectionSaveOutcome? _sectionSaveOutcome;

    public bool ShowSectionActions => HasAdministrationAccess &&
        (HasSectionChanges || (_savingSectionId is not null && _savingSectionId == SelectedSection?.Id)) &&
        (ShowAppearance || ShowVoiceLimits || ShowForumLimits || ShowBotDefaults ||
         SelectedSection?.Id is "general" or "media" or "roles" or "dataRetention" ||
         (SelectedSection?.Id == "connection" && ShowConnectionPassword) ||
         (SelectedSection?.Id == "fileLimits" && ShowFileLimits));

    public bool HasSectionChanges => SelectedSection?.Id == "integrations"
        ? ShowBotDefaults && HasRuntimeDraft("integrations")
        : HasUnsavedChangesForSection(SelectedSection?.Id);

    public bool CanResetSection => CanEdit && HasSectionChanges;

    private SectionSaveOutcome? CurrentSectionSaveOutcome =>
        _sectionSaveOutcome is { } outcome && outcome.SectionId == SelectedSection?.Id ? outcome : null;

    public object? SectionResult => _savingSectionId is null ? CurrentSectionSaveOutcome : null;
    public bool HasSectionResult => SectionResult is not null;
    public TextValue SectionActionHint => _savingSectionId is not null && _savingSectionId == SelectedSection?.Id
        ? TextValue.Resource("UiSaving")
        : WithRoleActionScope(SelectedSection?.Id == "roles" && CanSaveSection ? null : SectionDraftHint);
    public bool SectionSaveIsError => CurrentSectionSaveOutcome?.Failure is not null;

    [RelayCommand]
    private void DismissSectionResult()
    {
        if (!HasSectionResult) return;
        _sectionSaveOutcome = null;
        RefreshSectionCommands();
    }

    public TextValue SectionChangesHint => SectionResult switch
    {
        SectionSaveOutcome { Failure: null } when !HasSectionChanges => TextValue.Resource("UiChangesSaved"),
        SectionSaveOutcome { Failure: not null } outcome when HasSectionChanges => WithRoleActionScope(GetSectionFailureHint(outcome)),
        _ => SectionActionHint
    };

    private TextValue WithRoleActionScope(TextValue? status)
    {
        if (SelectedSection?.Id != "roles" || !HasSectionChanges) return status ?? SectionDraftHint;

        var scope = TextValue.Resource("AdminRoleSectionActionScope", UnsavedRoleDraftCount);
        return status is null ? scope : TextValue.Join("\n", status, scope);
    }

    private TextValue GetSectionFailureHint(SectionSaveOutcome outcome)
    {
        var saved = outcome.Saved.Count > 0
            ? TextValue.Resource("AdminSectionSaveConfirmed", TextValue.Join(", ", outcome.Saved))
            : TextValue.Resource("AdminSectionSaveFailed");
        var remaining = TextValue.Join(", ", SectionEdits.Where(edit => edit.Changed).Select(edit => edit.Label));
        IEnumerable<TextValue?> lines =
        [
            saved, TextValue.Resource("AdminSectionSaveRemaining", remaining),
            outcome.Failure?.ResourceKey == "AdminFailed" ? null : outcome.Failure,
            !CanSaveSection && CanEdit ? SectionDraftHint : null
        ];
        return TextValue.Join("\n", lines);
    }

    private TextValue SectionDraftHint => TextValue.Resource(SelectedSection?.Id switch
    {
        _ when IsBusy => "UiWorking",
        _ when !HasSectionChanges => "AdminSectionChangesNone",
        AppearanceSection or AppearanceAccentsSection when CanSaveSection => "AdminAppearanceChangesPending",
        _ when CanSaveSection => "UiUnsavedChanges",
        _ when ShowRuntimeConflict => "AdminRuntimeSettingsConflict",
        AppearanceSection when IsLightAccentInvalid || IsDarkAccentInvalid => "AdminAppearanceCheckAccents",
        AppearanceAccentsSection when IsCoverColorInvalid => "AdminAppearanceCheckProfile",
        "roles" when AllRoleDrafts().Any(item => !item.Draft.IsProfileValid) => "AdminRoleWorkspaceCheckProfile",
        _ => "AdminSectionChangesInvalid"
    });

    public bool CanSaveSection
    {
        get
        {
            if (!CanEdit) return false;
            var edits = SectionEdits;
            return edits.Any(edit => edit.Changed) && edits.All(edit => !edit.Changed || edit.Valid);
        }
    }

    private IReadOnlyList<SectionEdit> SectionEdits => SelectedSection?.Id switch
    {
        "general" =>
        [
            new SectionEdit(SettingsLoaded("general") && HasServerNameDraftChanges,
                CanSaveName, TextValue.Resource("UiServerName"), SaveNameCoreAsync),
            new SectionEdit(HasServerAboutDraftChanges, CanSaveServerAbout, ServerAboutEditLabel, SaveServerAboutCoreAsync),
            new SectionEdit(HasStartChannelDraftChanges, CanSaveStartChannel, TextValue.Resource("AdminStartChannel"),
                SaveStartChannelCoreAsync)
        ],
        "connection" =>
            [new SectionEdit(HasPasswordDraftChanges, CanSavePassword, TextValue.Resource("UiSharedServerPassword"), SavePasswordCoreAsync)],
        "media" =>
        [
            new SectionEdit(SettingsLoaded("media") && (StreamPreset, MicrophoneBitrate) != _savedMedia,
                CanSaveMediaQuality, TextValue.Resource("AdminMediaQuality"), SaveMediaQualityCoreAsync),
            new SectionEdit(SettingsLoaded("media") && (AfkEnabled, AfkName.Trim(), AfkMinutes) != _savedAfk,
                CanSaveAfk, TextValue.Resource("AdminAfk"), SaveAfkCoreAsync),
        ],
        "runtimeSettings" or "forumLimits" or "integrations" when ShowVoiceLimits || ShowForumLimits || ShowBotDefaults =>
        [
            new SectionEdit(HasRuntimeDraft(SelectedSection.Id), CanSaveRuntimeSettings,
                ShowBotDefaults ? TextValue.Resource("AdminRuntimeBotTimeZone") : SelectedSection.Name,
                SaveRuntimeSettingsCoreAsync)
        ],
        "dataRetention" =>
        [
            new SectionEdit(SettingsDraftChanged("dataRetention"), CanSaveDataStorage, TextValue.Resource("AdminDataRetention"),
                SaveDataStorageCoreAsync)
        ],
        AppearanceSection or AppearanceAccentsSection =>
        [
            new SectionEdit(HasAppearanceDraftChanges, CanPublishAppearance, TextValue.Resource("UiAppearance"),
                PublishAppearanceCoreAsync)
        ],
        "roles" => AllRoleDrafts().Select(item => new SectionEdit(true, item.Draft.IsValid,
            TextValue.Resource("AdminSectionSaveRole", item.Draft.Name.Trim()),
            () => SaveRoleDraftAsync(item.Id, item.Draft))).ToArray(),
        "fileLimits" when ShowFileLimits =>
        [
            new SectionEdit(HasFileLimitChanges, CanSaveFileSettings, TextValue.Resource("AdminFileWorkspace"),
                SaveFileSettingsCoreAsync)
        ],
        _ => []
    };

    private TextValue ServerAboutEditLabel => TextValue.Join(", ",
        ServerAboutDraft.Description != _savedServerAbout.Description ? TextValue.Resource("AdminGeneralDescriptionGroup") : string.Empty,
        ServerAboutDraft.Rules != _savedServerAbout.Rules ? TextValue.Resource("UiRules") : string.Empty);

    private IEnumerable<(Guid? Id, RoleEditorDraft Draft)> AllRoleDrafts()
    {
        foreach (var draft in _roleWorkspace.Drafts.Where(item => item.Key != SelectedRole?.Id))
            yield return (draft.Key, draft.Value);
        if (SelectedRole is not null && _roleWorkspace.NewDraft is not null) yield return (null, _roleWorkspace.NewDraft);
        if (HasRoleDraftChanges)
            yield return (SelectedRole?.Id, CurrentRoleDraft);
    }

    [RelayCommand(CanExecute = nameof(CanSaveSection))]
    private async Task SaveSectionAsync()
    {
        if (!CanSaveSection || SelectedSection is not { } section) return;
        var changes = SectionEdits.Where(edit => edit.Changed).ToArray();
        var saved = new List<TextValue>(changes.Length);
        _sectionSaveOutcome = null;
        _savingSectionId = section.Id;
        try
        {
            await RunAsync(async () =>
            {
                foreach (var change in changes)
                {
                    await change.Save();
                    saved.Add(change.Label);
                }

                _sectionSaveOutcome = new SectionSaveOutcome(section.Id, saved, null);
            }, onFailure: failure => _sectionSaveOutcome = new SectionSaveOutcome(section.Id, saved, failure));
        }
        finally
        {
            _savingSectionId = null;
            RefreshSectionCommands();
        }
    }

    [RelayCommand(CanExecute = nameof(CanResetSection))]
    private void ResetSection()
    {
        if (!CanResetSection) return;
        UpdateFormDrafts(() =>
        {
            RestoreSection(SelectedSection?.Id);
            ClearSectionResult();
        });
    }

    private void RestoreSection(string? id)
    {
        if (id is not null && _runtimeConflicts.Remove(id)) NotifyRuntimePage();
        switch (id)
        {
            case "general":
                if (CanManageServerSettings) NameDraft = _savedName;
                if (CanManageServerAbout) (ServerDescription, ServerRules) = _savedServerAbout;
                if (CanManageChannels)
                    StartChannel = StartChannels.FirstOrDefault(channel => channel.Id == _savedStartChannelId);
                break;
            case "connection":
                IsPasswordEditorOpen = false;
                NewPassword = string.Empty;
                RemovePassword = RevokeSessions = false;
                break;
            case "media":
                (StreamPreset, MicrophoneBitrate) = _savedMedia;
                (AfkEnabled, AfkName, AfkMinutes) = _savedAfk;
                break;
            case "runtimeSettings":
                MaximumVoiceParticipantsPerRoom = _savedRuntimeSettings.Participants;
                MaximumActiveVoiceRooms = _savedRuntimeSettings.Rooms;
                MaximumActiveVoicePeers = _savedRuntimeSettings.Peers;
                break;
            case "forumLimits":
                MaximumActiveForumTopics = _savedRuntimeSettings.ForumTopics;
                break;
            case "integrations" when _runtimeSettingsLoaded:
                DefaultBotTimeZone = _savedRuntimeSettings.TimeZone;
                break;
            case "dataRetention":
                RetentionDraft = _retention;
                break;
            case AppearanceSection:
            case AppearanceAccentsSection:
                (LightAccent, DarkAccent) = _savedAppearance;
                CoverColorDraft = _savedCoverColor;
                ClearBannerDraft();
                ClearCoverDraft();
                if (SelectedSection?.Id == AppearanceSection) PreviewWithoutCover = false;
                break;
            case "roles":
                ResetRoleDrafts();
                break;
            case "fileLimits":
                (MaximumFileMiB, FileQuotaMiB) = _fileLimits.Saved;
                break;
        }
    }

    private void ClearSectionResult()
    {
        _sectionSaveOutcome = null;
        IsWorkspaceConfirmationVisible = false;
        Status = string.Empty;
        RefreshFormCommands();
    }

    private void ResetRoleDrafts()
    {
        _suppressRoleDraftCache = true;
        try
        {
            _roleWorkspace.Clear();
            IsRoleExitConfirmationOpen = false;
            CancelDeleteRole();
            RestoreRoleDraft(SelectedRole);
        }
        finally
        {
            _suppressRoleDraftCache = false;
        }
    }

    partial void OnShowFileUploadsChanged(bool value)
    {
        if (value) CancelStorageCleanup();
        UpdateNavigation();
        RequestStorageCleanupCommand.NotifyCanExecuteChanged();
        ConfirmStorageCleanupCommand.NotifyCanExecuteChanged();
        RefreshSectionCommands();
    }

    private void RefreshSectionCommands()
    {
        RefreshNavigationDrafts();
        if (_savingSectionId is null && CurrentSectionSaveOutcome is { } outcome &&
            outcome.Failure is null == HasSectionChanges)
            _sectionSaveOutcome = null;
        OnPropertyChanged(nameof(ShowSectionActions));
        OnPropertyChanged(nameof(HasSectionChanges));
        OnPropertyChanged(nameof(CanResetSection));
        OnPropertyChanged(nameof(CanSaveSection));
        OnPropertyChanged(nameof(SectionChangesHint));
        OnPropertyChanged(nameof(SectionActionHint));
        OnPropertyChanged(nameof(SectionResult));
        OnPropertyChanged(nameof(HasSectionResult));
        OnPropertyChanged(nameof(SectionSaveIsError));
        SaveSectionCommand.NotifyCanExecuteChanged();
        ResetSectionCommand.NotifyCanExecuteChanged();
    }

    private sealed record SectionEdit(bool Changed, bool Valid, TextValue Label, Func<Task> Save);
    private sealed record SectionSaveOutcome(string SectionId, IReadOnlyList<TextValue> Saved, TextValue? Failure);
}
