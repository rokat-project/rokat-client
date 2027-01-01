using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Reconnects chat and applies message edits, deletion and reactions.</summary>
public sealed partial class TextChatViewModel
{
    [RelayCommand(CanExecute = nameof(CanReconnect))]
    private async Task ReconnectAsync()
    {
        try
        {
            await _coordinator.ReconnectAsync(_lifetimeToken).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                RefreshMessages();
                ClearActionError("reconnect");
            });
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "TextReconnect");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _transportError = false;
                _errorOwner = "reconnect";
                _errorKey = "TextReconnectFailed";
                ErrorText = TextValue.Resource(_errorKey);
            });
        }
    }

    private async Task SaveEditAsync(Models.Chat.ChatMessageItem item)
    {
        if (!item.CanSaveEdit) return;
        var message = item.Message;
        var draft = item.CaptureEdit();
        var submittedAttachments = item.EditAttachments.ToArray();
        if (string.IsNullOrWhiteSpace(draft.Text) && item.EditAttachments.Count == 0)
        {
            RequestMessageDelete(item, draft.Version, fromEdit: true);
            return;
        }
        try
        {
            await Dispatcher.UIThread.InvokeAsync(() => item.SetBusy(true));
            var saved = await _coordinator.EditMessageAsync(message.ChannelId, message.MessageId,
                draft.Version, draft.Text, draft.RemovedAttachmentIds, _lifetime.Token).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var unchanged = item.EditText == draft.Text &&
                                item.EditAttachments.SequenceEqual(submittedAttachments);
                if (unchanged)
                {
                    item.IsEditing = false;
                    item.EditAttachments.Clear();
                }
                else if (item.IsEditing)
                {
                    item.Update(saved);
                    item.RebaseEdit(saved);
                }
                ClearActionError($"edit:{item.Message.MessageId}");
                RefreshMessages();
            });
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ShowActionError(exception, owner: $"edit:{item.Message.MessageId}", channelId: item.Message.ChannelId);
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => item.SetBusy(false));
        }
    }

    private sealed record DeleteRequest(Models.Chat.ChatMessageItem Item, Guid MessageId, long Version,
        bool AsModerator, bool FromEdit);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MessageToDelete), nameof(IsMessageDeleteConfirmationOpen))]
    private partial DeleteRequest? PendingMessageDelete { get; set; }

    public Models.Chat.ChatMessageItem? MessageToDelete => PendingMessageDelete?.Item;
    public bool IsMessageDeleteConfirmationOpen => PendingMessageDelete is not null;

    private Task RequestMessageDeleteAsync(Models.Chat.ChatMessageItem item)
    {
        RequestMessageDelete(item, item.Message.Version, fromEdit: false);
        return Task.CompletedTask;
    }

    private void RequestMessageDelete(Models.Chat.ChatMessageItem item, long version, bool fromEdit)
    {
        var request = new DeleteRequest(item, item.Message.MessageId, version, item.IsModeratorDelete, fromEdit);
        if (PendingMessageDelete is null && IsCurrentDelete(request)) PendingMessageDelete = request;
    }

    private bool IsCurrentDelete(DeleteRequest request)
    {
        var item = request.Item;
        return !_lifetimeToken.IsCancellationRequested && SelectedChat is { CanRead: true } channel &&
               channel.Id == item.Message.ChannelId && Messages.Contains(item) && item.CanDelete && !item.IsBusy &&
               item.Message.MessageId == request.MessageId && item.Message.Version == request.Version &&
               item.IsModeratorDelete == request.AsModerator &&
               (!request.FromEdit || item.IsEditing && item.CanSaveEdit && item.EditAttachments.Count == 0 &&
                   string.IsNullOrWhiteSpace(item.EditText) && item.CaptureEdit().Version == request.Version);
    }

    [RelayCommand]
    private void CancelMessageDelete() => PendingMessageDelete = null;

    [RelayCommand]
    private async Task ConfirmMessageDeleteAsync()
    {
        if (PendingMessageDelete is not { } request) return;
        PendingMessageDelete = null;
        if (!IsCurrentDelete(request)) return;
        var item = request.Item;
        var message = item.Message;
        var owner = request.FromEdit ? $"edit:{message.MessageId}" : $"delete:{message.MessageId}";
        try
        {
            item.SetBusy(true);
            await _coordinator.DeleteMessageAsync(message.ChannelId, message.MessageId,
                request.Version, _lifetimeToken, request.AsModerator).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                item.IsEditing = false;
                item.EditAttachments.Clear();
                ClearActionError(owner);
                RefreshMessages();
            });
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ShowActionError(exception, owner: owner, channelId: message.ChannelId);
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() => item.SetBusy(false));
        }
    }

    private Task ToggleReactionAsync(Models.Chat.ChatMessageItem item, string emoji)
    {
        if (string.IsNullOrWhiteSpace(emoji) || !item.CanToggleReaction(emoji)) return Task.CompletedTask;
        try
        {
            var task = _coordinator.ToggleReactionAsync(item.Message.ChannelId, item.Message.MessageId, emoji);
            RefreshMessages();
            if (_observedReactionSends.Add(task))
                StartBackgroundOperation(() =>
                    ObserveReactionSendAsync(task, item.Message.ChannelId, item.Message.MessageId));
        }
        catch (Exception exception)
        {
            ShowActionError(exception, owner: $"reaction:{item.Message.MessageId}", channelId: item.Message.ChannelId);
        }

        return Task.CompletedTask;
    }
}
