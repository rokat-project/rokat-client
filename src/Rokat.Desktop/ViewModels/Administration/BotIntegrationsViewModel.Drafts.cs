using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Protects integration and webhook drafts when a local selection or refresh would replace the editor.</summary>
public sealed partial class BotIntegrationsViewModel
{
    /// <summary>Separates the last applied local profile from the grants shown in the access tab.</summary>
    private sealed record BotEditorState(string DisplayName, string CommandNamespace, string[] Permissions,
        Guid[] Channels, Guid[] ManageableRoleIds);

    private bool ProfileEdited => _savedEditor is { } saved &&
        (DisplayName.Trim() != saved.DisplayName.Trim() || CommandNamespace != saved.CommandNamespace);

    private bool AccessEdited => _savedEditor is { } saved && !AccessMatches(saved);

    private BotEditorState CaptureEditor() => new(DisplayName, CommandNamespace, _access.SelectedPermissions(),
        _access.SelectedChannels(), SelectedManageableRoles());

    private bool AccessMatches(BotEditorState state) =>
        _access.SelectedPermissions().SequenceEqual(state.Permissions) &&
        _access.SelectedChannels().SequenceEqual(state.Channels) &&
        SelectedManageableRoles().SequenceEqual(state.ManageableRoleIds);

    internal Func<bool> CaptureEditGuard()
    {
        if (!HasDraftChanges) return () => !HasDraftChanges;
        var editor = CaptureEditor();
        var webhook = (SelectedWebhook?.Source.Id, WebhookChannel?.Id, WebhookName, WebhookEnabled,
            WebhookAllowFiles, WebhookAllowRichContent, WebhookAllowMentions);
        return () => DisplayName == editor.DisplayName && CommandNamespace == editor.CommandNamespace &&
            AccessMatches(editor) && webhook == (SelectedWebhook?.Source.Id, WebhookChannel?.Id, WebhookName,
                WebhookEnabled, WebhookAllowFiles, WebhookAllowRichContent, WebhookAllowMentions);
    }

    public bool ShowBotReset => ShowBotOverview && ProfileEdited || ShowBotAccess && AccessEdited;

    [RelayCommand]
    private void ResetBotTab()
    {
        if (!CanEdit || !ShowBotReset || _savedEditor is not { } saved) return;
        CancelEditorDiscard();
        if (IsBotOverview)
        {
            DisplayName = saved.DisplayName;
            CommandNamespace = saved.CommandNamespace;
        }
        else
        {
            foreach (var permission in Permissions.Where(item => !item.Required))
                permission.Selected = saved.Permissions.Contains(permission.Permission);
            foreach (var channel in Channels) channel.Selected = saved.Channels.Contains(channel.Id);
            ApplyRoleEditor(saved.ManageableRoleIds);
        }
        RefreshPresentation();
    }

    private Action? _pendingEditorChange;
    private bool _changingIntegrationSelection;
    private bool _changingWebhookSelection;
    private bool _discardingEditorChanges;

    [ObservableProperty] public partial bool HasPendingEditorDiscard { get; private set; }

    private bool QueueEditorChange(Action action, bool hasChanges)
    {
        if (!hasChanges || _discardingEditorChanges) return false;
        _pendingEditorChange = action;
        HasPendingEditorDiscard = true;
        return true;
    }

    [RelayCommand]
    private void ConfirmEditorDiscard()
    {
        if (!CanEdit || _pendingEditorChange is not { } action) return;
        CancelEditorDiscard();
        _discardingEditorChanges = true;
        try
        {
            action();
        }
        finally
        {
            _discardingEditorChanges = false;
        }
    }

    [RelayCommand]
    private void CancelEditorDiscard()
    {
        _pendingEditorChange = null;
        HasPendingEditorDiscard = false;
    }

    partial void OnSelectedIntegrationChanged(BotIntegrationItem? oldValue, BotIntegrationItem? newValue)
    {
        if (_applying || _changingIntegrationSelection) return;
        if (CanManage && !_discardingEditorChanges && (ProfileEdited || AccessEdited))
        {
            _changingIntegrationSelection = true;
            try
            {
                SelectedIntegration = oldValue;
            }
            finally
            {
                _changingIntegrationSelection = false;
            }

            QueueEditorChange(() => SelectedIntegration = newValue, true);
            return;
        }

        CancelEditorDiscard();
        Intent = null;
        PendingDelete = false;
        ApplyEditor();
        if (newValue is null) return;

        IsWebhookWorkspace = false;
        IsBotEditorOpen = true;
        BotEditorTab = "overview";
    }

    partial void OnSelectedWebhookChanged(IncomingWebhookItem? oldValue, IncomingWebhookItem? newValue)
    {
        _webhookAvatarOperationRevision++;
        if (_changingWebhookSelection) return;
        var hasChanges = oldValue?.Source is { } source
            ? WebhookName.Trim() != source.Name || WebhookEnabled != source.Enabled ||
              WebhookAllowFiles != source.AllowFiles || WebhookAllowRichContent != source.AllowRichContent ||
              WebhookAllowMentions != source.AllowMentions
            : !string.IsNullOrWhiteSpace(WebhookName) || WebhookChannel is not null || WebhookAllowFiles ||
              WebhookAllowRichContent || WebhookAllowMentions;
        if (CanManage && !_discardingEditorChanges && hasChanges)
        {
            _changingWebhookSelection = true;
            try
            {
                SelectedWebhook = oldValue;
            }
            finally
            {
                _changingWebhookSelection = false;
            }

            QueueEditorChange(() => SelectedWebhook = newValue, true);
            return;
        }

        CancelEditorDiscard();
        ApplyWebhookEditor(newValue);
        if (newValue is not null) IsWebhookEditorOpen = true;
    }
}
