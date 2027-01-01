using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Infrastructure.Presentation;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Invalidates protected forum projections immediately and resolves explicit notifications through current server access.</summary>
public sealed partial class TextChatViewModel
{
    private void InvalidateForumAccess(Guid scope)
    {
        var selected = SelectedSummary;
        var affectsList = _forumSelection == scope || (selected?.Id == scope && IsForumList);
        var affectsTopic = _selectedForumPost is { } post && (post.Id == scope || post.ForumId == scope);
        if (!affectsList && !affectsTopic) return;

        _forumList.Invalidate();
        if (affectsList)
        {
            SaveForumDraft();
            _forumSelection = null;
            ResetForumPagination();
            _forumList.ClearPending();
            _forumSettings = null;
            ForumPosts.Clear();
            SetForumTagScope(null);
            ForumGuidelines = string.Empty;
            IsForumComposerOpen = false;
            IsForumSettingsOpen = false;
            IsForumLoading = false;
            OnPropertyChanged(nameof(HasForumPosts));
            OnPropertyChanged(nameof(HasForumGuidelines));
        }

        if (affectsTopic)
        {
            _selectedForumPost = null;
            IsForumPostEditorOpen = false;
            ForumThumbnails.Clear();
            ForumPostEditTags.Clear();
            ForumPostCustomTagDraft = string.Empty;
            ForumSuggestedReaction = string.Empty;
            _featureScope = null;
            _featureLoads.Cancel();
            ClearPinnedMessages();
            RefreshMessages();
        }

        NotifyForumCapabilities();
    }

    private long _explicitChannelSelection;

    private async Task<bool> ActivateForumNotificationAsync(TextNotificationActivation activation, Func<bool> isCurrent,
        CancellationToken cancellationToken, ConfirmNavigation confirmNavigation)
    {
        if (_lifetimeToken.IsCancellationRequested || activation.Context != ContextKey) return false;
        // A superseded topic can disappear during unsubscribe and refresh the projection on its own.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken, cancellationToken);
        var selection = _explicitChannelSelection;
        try
        {
            var post = await _forumApi.GetForumPostAsync(ServerAddress, _featureAccessToken,
                activation.ChannelId, linked.Token);
            if (!Current()) return false;
            var parent = _coordinator.Channels.FirstOrDefault(value => value.Id == post.ForumId);
            if (!ForumNotificationPolicy.CanActivate(activation, ContextKey, post, parent,
                    _coordinator.IsChannelReadable(post.ForumId))) return false;
            var settings = await _forumApi.GetForumAsync(ServerAddress, _featureAccessToken, post.ForumId, linked.Token);
            return await OpenResolvedForumPostAsync(post, settings, Current, linked.Token, confirmNavigation);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            _logger.WriteSafeFailure(error, "ForumNotificationActivation");
            if (Current()) SetActionError(error);
        }
        return false;

        bool Current() => !linked.IsCancellationRequested && isCurrent() && selection == _explicitChannelSelection;
    }
}
