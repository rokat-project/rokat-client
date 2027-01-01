using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Separates integration lists from focused editors while retaining unfinished local drafts.</summary>
public sealed partial class BotIntegrationsViewModel
{
    [ObservableProperty] public partial bool IsWebhookWorkspace { get; private set; }
    [ObservableProperty] public partial bool IsBotEditorOpen { get; private set; }
    [ObservableProperty] public partial bool IsWebhookEditorOpen { get; private set; }
    [ObservableProperty] public partial string BotEditorTab { get; private set; } = "overview";

    public bool ShowBotList => !IsWebhookWorkspace && !IsBotEditorOpen;
    public bool ShowWebhookList => IsWebhookWorkspace && !IsWebhookEditorOpen;
    public bool ShowBotEditor => !IsWebhookWorkspace && IsBotEditorOpen;
    public bool ShowWebhookEditor => IsWebhookWorkspace && IsWebhookEditorOpen;
    public bool ShowEditorBack => ShowBotEditor || ShowWebhookEditor;
    public bool ShowInstallationLink => ShowBotEditor && !HasManifest;
    public bool ShowBotTabs => ShowBotEditor && HasManifest;
    public bool IsBotOverview => BotEditorTab == "overview";
    public bool IsBotAccess => BotEditorTab == "access";
    public bool IsBotCommands => BotEditorTab == "commands";
    public bool ShowBotOverview => ShowBotTabs && IsBotOverview;
    public bool ShowBotAccess => ShowBotTabs && IsBotAccess;
    public bool ShowBotCommands => ShowBotTabs && IsBotCommands;
    public bool ShowBotFooter => ShowBotTabs && !IsBotCommands;
    public bool ShowWorkspaceFooter => ShowBotFooter || ShowWebhookEditor;
    public bool ShowProfileSave => ShowBotOverview && HasSelected;
    public bool ShowAccessSave => ShowBotAccess && HasSelected;
    public bool ShowConsentNext => ShowBotOverview && HasIntent;
    public bool ShowConsentApprove => ShowBotAccess && HasIntent;

    public bool HasBotEditorDraft => HasIntegrationDraftChanges || HasIntent ||
                                     (SelectedIntegration is null && InstallationUrl.Length > 0);

    public bool CanResumeBot => ShowBotList && HasBotEditorDraft;
    public bool CanResumeWebhook => ShowWebhookList && HasWebhookDraftChanges;

    public bool HasActiveEditorChanges =>
        ShowBotReset || ShowWebhookEditor && HasWebhookDraftChanges;

    [RelayCommand]
    private void OpenBots()
    {
        IsWebhookWorkspace = false;
        HideWebhookEndpoint();
    }

    [RelayCommand]
    private void OpenWebhooks()
    {
        IsWebhookWorkspace = true;
    }

    [RelayCommand]
    private void BackToIntegrationList()
    {
        if (IsWebhookWorkspace)
        {
            IsWebhookEditorOpen = false;
            HideWebhookEndpoint();
        }
        else
        {
            IsBotEditorOpen = false;
        }

        CancelEditorDiscard();
    }

    [RelayCommand]
    private void CancelWebhookEdit()
    {
        if (!CanEdit || !ShowWebhookEditor) return;
        void Discard()
        {
            ApplyWebhookEditor(SelectedWebhook);
            IsWebhookEditorOpen = false;
        }

        if (!QueueEditorChange(Discard, HasWebhookDraftChanges)) Discard();
    }

    [RelayCommand]
    private void OpenIntegration(BotIntegrationItem item)
    {
        if (!CanEdit) return;
        if (SelectedIntegration?.Id == item.Id)
        {
            IsWebhookWorkspace = false;
            IsBotEditorOpen = true;
        }
        else
        {
            SelectedIntegration = item;
        }
    }

    [RelayCommand]
    private void OpenWebhook(IncomingWebhookItem item)
    {
        if (!CanEdit) return;
        if (SelectedWebhook?.Id == item.Id) IsWebhookEditorOpen = true;
        else SelectedWebhook = item;
    }

    /// <summary>Restores the changed editor even if the other integration tab is selected.</summary>
    internal void ResumeDraft()
    {
        if (HasWebhookDraftChanges && (IsWebhookWorkspace || !HasIntegrationDraftChanges))
        {
            OpenWebhooks();
            ResumeWebhook();
        }
        else if (HasIntegrationDraftChanges)
        {
            OpenBots();
            ResumeBot();
            if (!ShowBotReset) BotEditorTab = ProfileEdited ? "overview" : "access";
        }
    }

    [RelayCommand]
    private void ResumeBot()
    {
        IsBotEditorOpen = true;
    }

    [RelayCommand]
    private void ResumeWebhook()
    {
        IsWebhookEditorOpen = true;
    }

    [RelayCommand]
    private void OpenBotTab(string tab)
    {
        if (tab is "overview" or "access" or "commands") BotEditorTab = tab;
    }

    /// <summary>Updates the list without replacing an editor that contains unsaved changes.</summary>
    internal void ApplyProposalSnapshot(IReadOnlyList<BotInstallationDto> installations)
    {
        if (!CanManage) return;
        if (IsBusy)
        {
            // A notification can arrive while the editor is still loading channels and roles.
            _pendingProposalSnapshot = installations;
            return;
        }
        if (!IntegrationsLoaded) return;
        var current = Integrations.ToDictionary(row => row.Id, row => row.Source);
        var latest = installations.Select(bot => current.TryGetValue(bot.Id, out var row) && row.Version > bot.Version
            ? row : bot).ToArray();
        var preserveEditor = HasBotEditorDraft;
        ApplyList(latest, preserveEditor);
        if (!preserveEditor && SelectedIntegration is not null) ApplyEditor();
        if (!preserveEditor && SelectedIntegration is null) IsBotEditorOpen = false;
    }

    /// <summary>Opens the access editor only for the current proposal and preserves existing drafts.</summary>
    internal bool OpenProposal(Guid id, string hash)
    {
        if (!CanEdit || !Integrations.Any(x => x.Id == id && x.NeedsApproval &&
                x.Source.ProposedManifestHash == hash)) return false;
        if (HasBotEditorDraft && (SelectedIntegration?.Id != id ||
                SelectedIntegration.Source.ProposedManifestHash != hash)) return false;
        if (!HasBotEditorDraft) SelectInstallation(id);
        else
        {
            IsWebhookWorkspace = false;
            IsBotEditorOpen = true;
        }
        BotEditorTab = "access";
        return true;
    }

    private void NotifyWorkspace()
    {
        foreach (var name in new[]
                 {
                     nameof(ShowBotList), nameof(ShowWebhookList), nameof(ShowBotEditor),
                     nameof(ShowWebhookEditor), nameof(ShowEditorBack), nameof(ShowInstallationLink),
                     nameof(ShowBotTabs),
                     nameof(IsBotOverview), nameof(IsBotAccess), nameof(IsBotCommands), nameof(ShowBotOverview),
                     nameof(ShowBotAccess), nameof(ShowBotCommands), nameof(ShowBotFooter), nameof(ShowWorkspaceFooter),
                     nameof(ShowProfileSave),
                     nameof(ShowAccessSave), nameof(ShowConsentNext), nameof(ShowConsentApprove),
                     nameof(HasBotEditorDraft),
                     nameof(CanResumeBot), nameof(CanResumeWebhook), nameof(HasActiveEditorChanges), nameof(ShowBotReset)
                 }) OnPropertyChanged(name);
    }
}
