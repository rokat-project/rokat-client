using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Infrastructure.Presentation;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Ends a settings session without carrying uncommitted fields into a later visit.</summary>
public sealed partial class AdministrationViewModel
{
    internal Task WaitForSavesAsync() => UnsavedChangesPrompt.WaitForSavesAsync(
        SaveSectionCommand, NetworkSettings.SaveCommand, NetworkSettings.ConfirmSaveCommand,
        AutoModeration?.SaveRuleCommand, AutoModeration?.SaveFeedbackCommand,
        BotIntegrations?.SaveProfileCommand, BotIntegrations?.SaveAccessCommand, BotIntegrations?.SaveWebhookCommand,
        BotIntegrations?.ApproveCommand, BotIntegrations?.CancelInstallationCommand, BotIntegrations?.ConfirmDeleteCommand,
        BotIntegrations?.EnableCommand, BotIntegrations?.DisableCommand, BotIntegrations?.RefreshConfigurationCommand,
        BotIntegrations?.RotateWebhookCommand, BotIntegrations?.DeleteWebhookCommand,
        BotIntegrations?.ChooseWebhookAvatarCommand, BotIntegrations?.RemoveWebhookAvatarCommand,
        EmojiCatalog?.UploadSelectedCommand, ConnectionLinksPanel?.CreateTrackedLinkCommand);

    /// <summary>Distinguishes new input during a topic subscription from a routine permissions refresh.</summary>
    internal Func<bool> CaptureEditGuard()
    {
        if (!HasUnsavedFormChanges) return () => !HasUnsavedFormChanges;
        var fields = Inputs();
        var roles = AllRoleDrafts().OrderBy(item => item.Id).ToArray();
        var integrations = BotIntegrations?.CaptureEditGuard();
        return () => fields.Equals(Inputs()) && roles.SequenceEqual(AllRoleDrafts().OrderBy(item => item.Id)) &&
            (integrations?.Invoke() ?? BotIntegrations?.HasDraftChanges != true);

        object Inputs() => new
        {
            NameDraft,
            ServerAboutDraft,
            StartChannelId = StartChannel?.Id,
            AfkEnabled,
            AfkName,
            AfkMinutes,
            StreamPreset,
            MicrophoneBitrate,
            RuntimeDraft,
            RetentionDraft,
            MaximumFileMiB,
            FileQuotaMiB,
            AppearanceDraft,
            CoverColorDraft,
            _bannerContent,
            _removeBanner,
            BannerDraftCrop,
            _coverContent,
            _removeCover,
            CoverDraftCrop,
            Network = NetworkSettings.HasChanges ? NetworkSettings.CreateOptions() : null,
            Rule = AutoModeration?.Editor?.Fingerprint(),
            Feedback = (AutoModeration?.SelectedEvent?.Id, AutoModeration?.FalsePositive, AutoModeration?.FeedbackComment)
        };
    }

    [RelayCommand]
    private async Task CloseAsync()
    {
        if (_disposed || UnsavedChanges.IsOpen || NetworkSettings.IsConfirmationVisible && !NetworkSettings.IsSaving)
            return;
        await UnsavedChangesPrompt.WaitUntilIdleAsync(WaitForSavesAsync);
        if (_disposed || UnsavedChanges.IsOpen) return;
        if (ChangedSections is { Count: > 0 } sections)
            UnsavedChanges.Request(sections, Finish, this);
        else Finish();

        void Finish()
        {
            if (_disposed) return;
            DiscardWorkspaceChanges();
            Hide();
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    internal void DiscardWorkspaceChanges()
    {
        UpdateFormDrafts(() =>
        {
            foreach (var section in DraftSections) RestoreSection(section.Id);
            RestoreSection("connection");
            PreviewWithoutCover = false;
            AutoModeration?.DiscardDrafts();
            BotIntegrations?.DiscardDrafts();
            NetworkSettings.ResetChanges();
            ConnectionLinksPanel?.ResetTrackedLinkForm();
            EmojiCatalog?.ClearUploadSelection();
            ClearSectionResult();
        });
    }

    partial void OnIsPasswordEditorOpenChanged(bool value)
    {
        if (value) return;
        NewPassword = string.Empty;
        RemovePassword = RevokeSessions = false;
    }
}
