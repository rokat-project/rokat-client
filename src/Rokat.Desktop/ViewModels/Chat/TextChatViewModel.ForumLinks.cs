using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Resolves internal content references through the current profile's server-authorized channel access.</summary>
public sealed partial class TextChatViewModel
{
    private readonly ChatContentLinks _contentLinks;
    private Guid? _selectionMessageNavigationId;
    private Func<string, Task<bool>>? _writeContentLink;
    private long _contentLinkClipboardRevision;

    internal void SetContentLinkClipboard(Func<string, Task<bool>>? writer)
    {
        if (ReferenceEquals(_writeContentLink, writer)) return;
        _writeContentLink = writer;
        _contentLinkClipboardRevision++;
    }

    internal void ClearContentLinkClipboard(Func<string, Task<bool>> writer)
    {
        if (ReferenceEquals(_writeContentLink, writer)) SetContentLinkClipboard(null);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task CopyMessageLinkAsync(ChatMessageItem? item) =>
        CopyContentLinkAsync(item is null ? null : GetMessageLink(item));

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task CopyForumPostLinkAsync(ForumPostItem? item) =>
        CopyContentLinkAsync(item is null ? null : _contentLinks.GetForumPostLink(item, SelectedSummary));

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task CopyForumTopicLinkAsync() => CopyContentLinkAsync(_contentLinks.GetForumTopicLink(_selectedForumPost, SelectedSummary));

    private async Task CopyContentLinkAsync(string? link)
    {
        if (link is null || _lifetimeToken.IsCancellationRequested || _writeContentLink is not { } write) return;
        var clipboardRevision = _contentLinkClipboardRevision;
        var navigation = _forumNavigation.Version;
        var channel = SelectedSummary?.Id;

        try
        {
            await write(link);
        }
        catch (Exception)
        {
            if (!_lifetimeToken.IsCancellationRequested && clipboardRevision == _contentLinkClipboardRevision &&
                navigation == _forumNavigation.Version && SelectedSummary?.Id == channel)
                ShowAttachmentError();
        }
    }

    public Guid? PendingMessageNavigationId { get; private set; }

    public void ConsumePendingMessageNavigation(Guid messageId)
    {
        if (PendingMessageNavigationId == messageId) PendingMessageNavigationId = null;
    }

    public Task<bool> NavigateContentLinkAsync(ContentLink link)
    {
        return NavigateContentLinkAsync(link, CancellationToken.None);
    }

    public Task<bool> NavigateContentLinkAsync(ContentLink link, CancellationToken cancellationToken) =>
        NavigateContentLinkAsync(link, cancellationToken, null);

    internal async Task<bool> NavigateContentLinkAsync(ContentLink link, CancellationToken cancellationToken,
        ConfirmNavigation? confirmNavigation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken, cancellationToken);
        var token = linked.Token;
        if (link.ServerAddress != ServerAddress || token.IsCancellationRequested) return false;
        BeginMessageNavigation(linked, cancellationToken);
        var navigation = _forumNavigation.Version;
        var origin = SelectedSummary?.Id;

        bool IsCurrent()
        {
            return !token.IsCancellationRequested &&
                   navigation == _forumNavigation.Version && SelectedSummary?.Id == origin;
        }

        try
        {
            var resolved = await _contentLinks.ResolveAsync(link, IsCurrent, token);
            if (!IsCurrent()) return false;
            if (resolved is not { } target)
            {
                ShowContentLinkUnavailable();
                return false;
            }

            var channel = target.Channel;
            if (target is { Post: { } post, Settings: { } settings })
            {
                var opened = await OpenResolvedForumPostAsync(post, settings, IsCurrent, token, confirmNavigation);
                if (!opened || token.IsCancellationRequested ||
                    SelectedSummary?.Id != post.Id || !_coordinator.IsChannelReadable(post.Id) ||
                    !_coordinator.IsChannelReadable(post.ForumId)) return false;
                origin = post.Id;
                navigation = _forumNavigation.Version;

                if (link.MessageId is not { } forumMessageId)
                {
                    ClearActionError("content-link");
                    return true;
                }

                var forumMessage = await _coordinator.LoadMessageContextAsync(link.ChannelId, forumMessageId, token);
                if (!IsCurrent()) return false;
                if (forumMessage is null || forumMessage.IsDeleted)
                {
                    ShowContentLinkUnavailable();
                    return false;
                }

                RefreshMessages();
                SetLocatedMessage(forumMessageId);
                PendingMessageNavigationId = forumMessageId;
                NotifyMessageNavigation(forumMessageId);
                ClearActionError("content-link");
                return true;
            }

            if (link.MessageId is not { } messageId)
            {
                var approval = await PrepareToLeaveEditorsAsync(channel.Id, IsCurrent, confirmNavigation);
                if (approval is null) return false;
                CommitEditorLeave(approval);
                var row = Channels.FirstOrDefault(item => item.Summary.Id == channel.Id);
                SelectedChannelItem = new ChatChannelItem(channel, row?.Depth ?? 0, _coordinator.GetUnread(channel.Id));
                origin = channel.Id;
                navigation = _forumNavigation.Version;
                ClearActionError("content-link");
                return true;
            }

            // Load and validate the target message before changing the selected channel.
            var message = await _coordinator.LoadMessageContextAsync(channel.Id, messageId, token);
            if (!IsCurrent()) return false;
            if (message is null || message.IsDeleted)
            {
                ShowContentLinkUnavailable();
                return false;
            }

            var leave = await PrepareToLeaveEditorsAsync(channel.Id, IsCurrent, confirmNavigation);
            if (leave is null) return false;
            CommitEditorLeave(leave);
            var selectedRow = Channels.FirstOrDefault(item => item.Summary.Id == channel.Id);
            var switchingChannel = SelectedSummary?.Id != channel.Id;
            _selectionMessageNavigationId = switchingChannel ? messageId : null;
            try
            {
                SelectedChannelItem = new ChatChannelItem(channel, selectedRow?.Depth ?? 0,
                    _coordinator.GetUnread(channel.Id));
            }
            finally
            {
                _selectionMessageNavigationId = null;
            }
            origin = channel.Id;
            navigation = _forumNavigation.Version;
            // Switching channels can start a tail restore from the view; return the loaded window to the target.
            if (switchingChannel)
            {
                await RestoreHistoryPositionAsync(channel.Id, message.Sequence, token);
                if (!IsCurrent()) return false;
            }
            RefreshMessages();
            SetLocatedMessage(messageId);
            PendingMessageNavigationId = messageId;
            NotifyMessageNavigation(messageId);
            ClearActionError("content-link");
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception error)
        {
            if (!IsCurrent()) return false;

            if (error is AppApiException { StatusCode: 403 or 404 } or
                AppApiException { ServerCode: ApiErrorCodes.Forbidden or ApiErrorCodes.ChannelNotFound })
                ShowContentLinkUnavailable();
            else SetActionError(error);

            return false;
        }
        finally
        {
            EndMessageNavigation(linked);
        }
    }

    public string? GetChannelLink(ChannelSummary channel) => _contentLinks.GetChannelLink(channel);
    internal bool CanCopyChannelLink(ChannelSummary channel) => _contentLinks.CanCopyChannelLink(channel);
    private string? GetMessageLink(ChatMessageItem item) => _contentLinks.GetMessageLink(item, SelectedSummary);

    internal void ShowContentLinkUnavailable(bool serverUnavailable = false)
    {
        _transportError = false;
        _errorOwner = "content-link";
        _errorKey = serverUnavailable ? "ContentLinkServerUnavailable" : "ContentLinkUnavailable";
        ErrorText = TextValue.Resource(_errorKey);
    }
}
