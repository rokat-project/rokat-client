using Rokat.Client.Core.Transport;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Restores replies only alongside the original channel's message content.</summary>
public sealed partial class TextChatViewModel
{
    private readonly Dictionary<Guid, ChatMessageItem> _channelReplies = [];
    private long _replySelectionVersion;
    private Guid? _botReplyChannel;
    private ChatMessageItem? _replyBeforeBot;
    private void BeginBotReplyScope(Guid channel)
    {
        if (_botReplyChannel == channel) return;
        _botReplyChannel = channel;
        _replyBeforeBot = ReplyTarget;
        _replySelectionVersion++;
    }
    private void EndBotReplyScope(Guid channel, bool restore)
    {
        if (_botReplyChannel != channel) return;
        var previous = _replyBeforeBot;
        _botReplyChannel = null;
        _replyBeforeBot = null;
        _replySelectionVersion++;
        if (SelectedSummary?.Id == channel) ReplyTarget = restore ? previous : null;
    }

    internal static bool HasReplyContent(string text, int attachmentCount) =>
        !string.IsNullOrWhiteSpace(text) || attachmentCount > 0;

    private void RememberChannelReply(Guid? channel)
    {
        if (channel is { } id)
        {
            var inBotScope = _botReplyChannel == id;
            var reply = inBotScope ? _replyBeforeBot : ReplyTarget;
            if (reply is not null && reply.Message.ChannelId == id &&
                _coordinator.CanRetainChannelDraft(id) &&
                (inBotScope || HasReplyContent(Draft, DraftAttachments.Count)))
                _channelReplies[id] = reply;
            else
                _channelReplies.Remove(id);
        }
        ReplyTarget = null;
    }

    private void RestoreChannelReply()
    {
        if (SelectedSummary is not { CanRead: true } channel ||
            !_coordinator.IsChannelReadable(channel.Id) ||
            !_channelReplies.Remove(channel.Id, out var saved) ||
            !HasReplyContent(Draft, DraftAttachments.Count)) return;

        var row = Messages.FirstOrDefault(item => item.Message.MessageId == saved.Message.MessageId) ?? saved;
        RestoreReplyTarget(row);
    }

    private void RestoreReplyTarget(ChatMessageItem row, bool validate = true)
    {
        row.UpdatePermissions(Permissions);
        if (!row.CanRetainDraftReply) return;
        ReplyTarget = row;
        if (!Messages.Contains(row)) HistoryRetention.RetainProtectedRow(row);
        if (!validate) return;
        var version = _replySelectionVersion;
        var token = _historySelectionLifetime.Token;
        StartBackgroundOperation(() => ValidateRestoredReplyAsync(row.Message.ChannelId, row, version, token));
    }

    private async Task ValidateRestoredReplyAsync(Guid channel, ChatMessageItem row, long version,
        CancellationToken token)
    {
        bool Current() => !token.IsCancellationRequested && SelectedSummary?.Id == channel &&
                          _replySelectionVersion == version && ReferenceEquals(ReplyTarget, row);
        try
        {
            var message = await _apis.Text.GetMessageAsync(ServerAddress, _featureAccessToken, channel,
                row.Message.MessageId, token);
            if (!Current()) return;
            if (message.IsDeleted) ReplyTarget = null;
            else if (row.NeedsUpdate(message)) row.Update(message);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (AppApiException error) when (error.StatusCode is 403 or 404)
        {
            if (Current()) ReplyTarget = null;
        }
        catch (Exception)
        {
            // A transient failure does not establish that the reply is unavailable.
        }
    }

    private void ForgetChannelReply(Guid channel)
    {
        _channelReplies.Remove(channel);
        if (_botReplyChannel == channel) _replyBeforeBot = null;
        if (ReplyTarget?.Message.ChannelId == channel) ReplyTarget = null;
    }
}
