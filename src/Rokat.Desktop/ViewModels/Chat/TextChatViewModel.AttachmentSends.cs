using System.Collections.ObjectModel;
using Rokat.Client.Core.Text;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Keeps submitted attachment messages in their original channel while the composer accepts the next draft.</summary>
public sealed partial class TextChatViewModel
{
    private readonly List<Models.Chat.ChatAttachmentOutgoingItem> _attachmentSends = [];
    private int _activeBotFileTransfers;
    public ObservableCollection<Models.Chat.ChatAttachmentOutgoingItem> AttachmentSends { get; } = [];

    internal bool HasRunningTransfers => IsSendingVoice || Volatile.Read(ref _activeBotFileTransfers) > 0 ||
        _attachmentSends.Any(row => row is { IsVisible: true, IsFailed: false }) ||
        _forumSubmissions.HasActiveTransfer() ||
        Downloads.HasActiveDownloads || Catalog?.Downloads.HasActiveDownloads == true ||
        Catalog?.Uploads.Transfers.Any(row => row.IsActiveTransfer || row.IsRunning || row.IsPublishing) == true;

    private void BeginBotFileTransfer() => Interlocked.Increment(ref _activeBotFileTransfers);

    private void EndBotFileTransfer() => Interlocked.Decrement(ref _activeBotFileTransfers);

    private void RefreshAttachmentSends()
    {
        foreach (var row in _attachmentSends.Where(row =>
                         row.Submission.State is TextAttachmentSendState.Sent or TextAttachmentSendState.Cancelled)
                     .ToArray())
        {
            row.StateChanged -= RefreshAttachmentSends;
            _attachmentSends.Remove(row);
            _ = row.StopAsync();
        }

        var visible = _attachmentSends.Where(row => row.Submission.ChannelId == SelectedSummary?.Id &&
                                                    row.Submission.State is not (TextAttachmentSendState.Sent
                                                        or TextAttachmentSendState.Cancelled) &&
                                                    _coordinator.IsChannelReadable(row.Submission.ChannelId)).ToArray();
        if (visible.SequenceEqual(AttachmentSends)) return;
        AttachmentSends.Clear();
        foreach (var row in visible) AttachmentSends.Add(row);
    }
}
