using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Exposes channel navigation and opens quoted messages, loading their history context when needed.</summary>
public sealed partial class TextChatViewModel
{
    private CancellationTokenSource? _activeMessageNavigation;

    public IEnumerable<Models.Voice.VoiceChannelItem> VisibleVoiceChannels => VoiceChannels;

    // A cached destination also supersedes a page still being fetched by another navigation command.
    internal void BeginMessageNavigation(CancellationTokenSource request, CancellationToken caller = default)
    {
        // The shell can already own this link while it verifies the server and channel.
        if (_activeMessageNavigation?.Token == caller) return;
        // Cancel the search owner first so even a synchronous completion cannot report an unavailable result.
        SearchPanel?.CancelNavigationExcept(caller);
        var previous = _activeMessageNavigation;
        _activeMessageNavigation = request;
        PendingMessageNavigationId = null;
        previous?.Cancel();
    }

    internal void EndMessageNavigation(CancellationTokenSource request)
    {
        if (ReferenceEquals(_activeMessageNavigation, request)) _activeMessageNavigation = null;
    }

    [RelayCommand]
    private void SelectTextChannel(Models.Chat.ChatChannelItem? item)
    {
        if (item?.IsSelectable == true) SelectedChannelItem = item;
    }

    [RelayCommand]
    private async Task NavigateToReplyAsync(Models.Chat.ChatMessageItem item)
    {
        if (!IsCurrentFeatureMessage(item) || !item.CanNavigateToReply ||
            item.Message.ReplyPreview is not { } reply) return;
        var channelId = item.Message.ChannelId;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(FeatureLoadToken, _lifetimeToken);
        var token = linked.Token;
        if (token.IsCancellationRequested) return;
        BeginMessageNavigation(linked);
        try
        {
            // A previous request may have moved the coordinator's window before its UI refresh was dispatched.
            var message = Messages.Any(row => row.Message.MessageId == reply.MessageId)
                ? _coordinator.GetMessages(channelId).FirstOrDefault(row => row.MessageId == reply.MessageId)
                : null;
            if (message is null)
            {
                message = await _coordinator.LoadMessageContextAsync(channelId, reply.MessageId, token);
                if (token.IsCancellationRequested || SelectedSummary?.Id != channelId ||
                    !_coordinator.IsChannelReadable(channelId)) return;
                RefreshMessages();
            }

            if (message is null || message.IsDeleted)
            {
                _transportError = false;
                _errorOwner = null;
                _errorKey = "ReplyUnavailable";
                ErrorText = TextValue.Resource(_errorKey);
                return;
            }

            SetLocatedMessage(message.MessageId);
            NotifyMessageNavigation(message.MessageId);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!token.IsCancellationRequested && SelectedSummary?.Id == channelId)
                ShowActionError(exception, channelId: channelId);
        }
        finally
        {
            EndMessageNavigation(linked);
        }
    }
}
