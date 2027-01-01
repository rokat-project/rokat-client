using Avalonia.Threading;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Refreshes local outgoing rows independently of server events and owns background delivery failures.</summary>
public sealed partial class TextChatViewModel
{
    private IReadOnlyList<TextOutgoingItem> _outgoingSnapshot = [];
    private readonly HashSet<Task> _observedReactionSends = [];

    private void OnOutgoingChanged(TextChannelCoordinator coordinator, Guid channelId)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_lifetimeToken.IsCancellationRequested && SelectedSummary?.Id == channelId) RefreshMessages();
        });
    }

    private async Task FlushMessagesAsync()
    {
        try
        {
            await _coordinator.FlushOutgoingAsync(_lifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ShowActionError(exception, true);
        }
    }

    private void RetryOutgoingMessage(ChatMessageItem item)
    {
        if (item.NeedsModerationRevision)
        {
            StartBackgroundOperation(() => RestoreRejectedMessageAsync(item.Message.ChannelId, item.Message.ClientMessageId));
            return;
        }

        _coordinator.RetryOutgoing(item.Message.ChannelId, item.Message.ClientMessageId);
        RefreshMessages();
        StartBackgroundOperation(() => Task.Run(FlushMessagesAsync, _lifetimeToken));
    }

    private bool CanRestoreRejectedMessage(Guid channelId, string errorOwner)
    {
        if (_lifetimeToken.IsCancellationRequested || SelectedSummary?.Id != channelId ||
            !_coordinator.IsChannelReadable(channelId)) return false;
        if (!HasReplyContent(Draft, DraftAttachments.Count) && ReplyTarget is null &&
            _botReplyChannel != channelId &&
            !MessageEditors.Any(row => row.Message.ChannelId == channelId && row.IsEditing)) return true;
        _errorOwner = errorOwner;
        _errorKey = "AutoModDraftOccupied";
        _transportError = false;
        ErrorText = Localization.TextValue.Resource(_errorKey);
        return false;
    }

    private async Task RestoreRejectedMessageAsync(Guid channelId, Guid clientMessageId)
    {
        var owner = $"restore:{clientMessageId}";
        TextOutgoingItem? Pending() => _coordinator.GetOutgoing(channelId)
            .FirstOrDefault(message => message.ClientMessageId == clientMessageId && message.State == TextOutgoingState.Failed);
        if (Pending() is not { } outgoing || !CanRestoreRejectedMessage(channelId, owner)) return;

        ChatMessageItem? row = null;
        var validate = true;
        if (outgoing.ReplyToMessageId is { } replyId && outgoing.ReplyPreview is not { IsDeleted: true })
        {
            ChatMessageItem? FindRow() => Messages.Concat(HistoryRetention.Retained.Values)
                .FirstOrDefault(item => item.Message.ChannelId == channelId && item.Message.MessageId == replyId);
            row = FindRow();
            if (row is null)
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken,
                    _historySelectionLifetime.Token, _historyCacheLifetime.Token);
                MessageDto? source;
                try
                {
                    source = await _coordinator.GetStoredMessageSnapshotAsync(channelId, replyId, lifetime.Token);
                    if (source is null)
                    {
                        source = await _apis.Text.GetMessageAsync(ServerAddress, _featureAccessToken, channelId,
                            replyId, lifetime.Token);
                        validate = false;
                    }
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
                catch (AppApiException error) when (error.StatusCode is 403 or 404) { source = null; }
                catch (Exception error)
                {
                    if (!lifetime.IsCancellationRequested && Pending() is not null) SetActionError(error, owner);
                    return;
                }

                if (lifetime.IsCancellationRequested || Pending() is not { } current ||
                    !CanRestoreRejectedMessage(channelId, owner) || SelectedSummary is not { } channel) return;
                // Live deletion can reach the queue while the older HTTP response is still in flight.
                if (current.ReplyPreview is not { IsDeleted: true } && source is { IsDeleted: false } &&
                    source.MessageId == replyId && source.ChannelId == channelId)
                    row = FindRow() ?? CreateMessageRow(source, channel);
            }
        }

        ClearActionError(owner);
        Draft = outgoing.Content;
        if (row is not null) RestoreReplyTarget(row, validate);
        _coordinator.DiscardOutgoing(channelId, clientMessageId);
        RefreshMessages();
    }

    private void DiscardOutgoingMessage(ChatMessageItem item)
    {
        ClearActionError($"restore:{item.Message.ClientMessageId}");
        _coordinator.DiscardOutgoing(item.Message.ChannelId, item.Message.ClientMessageId);
        RefreshMessages();
    }

    private async Task ObserveReactionSendAsync(Task task, Guid channelId, Guid messageId)
    {
        try
        {
            await task.ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() => ClearActionError($"reaction:{messageId}"));
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "MessageReaction");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!_lifetimeToken.IsCancellationRequested && SelectedSummary?.Id == channelId &&
                    _coordinator.IsChannelReadable(channelId))
                    SetActionError(exception, $"reaction:{messageId}");
            });
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _observedReactionSends.Remove(task);
                if (!_lifetimeToken.IsCancellationRequested) RefreshMessages();
            });
        }
    }
}
