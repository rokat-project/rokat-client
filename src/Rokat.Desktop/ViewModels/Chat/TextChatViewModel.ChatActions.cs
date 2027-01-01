using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Exposes permission-aware attachment and emoji actions for the chat composer and message controls.</summary>
public sealed partial class TextChatViewModel
{
    private bool _lastCanAttachFiles;
    private bool _lastCanDownloadAttachments;

    public bool CanAttachFiles => CanCompose &&
                                  Permissions.HasFlag(ChannelPermission.AttachFiles);

    public bool CanDownloadAttachments => SelectedChat is { CanRead: true } channel &&
                                          _coordinator.IsChannelReadable(channel.Id) &&
                                          Permissions.HasFlag(ChannelPermission.ViewChannel);

    public Administration.ChannelSettingsViewModel ChannelSettings { get; }

    internal void ReportDownloadSaved() => AttachmentErrorText = string.Empty;

    [RelayCommand]
    private void DismissAttachmentError() => AttachmentErrorText = string.Empty;

    internal void ShowAttachmentError()
    {
        AttachmentErrorText = TextValue.Resource("UiCouldNotOpenTheFileCheckThatItExists");
    }

    private void RefreshChatActions()
    {
        Downloads.SelectScope(SelectedSummary?.Id, CanDownloadAttachments);
        ChannelSettings.ApplySnapshot(
            SelectedChat is { CanRead: true } selected ? selected.Settings : null,
            SelectedChat is { CanRead: true } ? Permissions : null);
        RefreshExtendedChatActions();
        if (_lastCanAttachFiles != CanAttachFiles)
        {
            _lastCanAttachFiles = CanAttachFiles;
            OnPropertyChanged(nameof(CanAttachFiles));
            OnPropertyChanged(nameof(ComposeStatusText));
            SendCommand.NotifyCanExecuteChanged();
        }

        if (_lastCanDownloadAttachments == CanDownloadAttachments) return;

        _lastCanDownloadAttachments = CanDownloadAttachments;
        OnPropertyChanged(nameof(CanDownloadAttachments));
    }

    /// <summary>Rechecks the current conversation before using an open reaction picker selection.</summary>
    [Client.Core.ClientOperation("text.react")]
    [Client.Core.ClientOperation("text.unreact")]
    public Task ReactAsync(Models.Chat.ChatMessageItem item, string emoji)
    {
        if (SelectedSummary?.Id != item.Message.ChannelId || !Messages.Contains(item) || item.IsBusy)
            return Task.CompletedTask;
        return ToggleReactionAsync(item, emoji);
    }
}
