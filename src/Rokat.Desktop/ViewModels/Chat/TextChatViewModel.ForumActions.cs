using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Applies forum settings and topic changes within the current navigation scope.</summary>
public sealed partial class TextChatViewModel
{
    [RelayCommand]
    private Task SaveForumSettingsAsync()
    {
        return RunForumActionAsync(async () =>
        {
            if (_forumSettings is not { } settings || !CanEditForumSettings ||
                settings.ForumId != SelectedSummary?.Id) return;
            if (!TryReadForumAvailableTags(out var tags)) return;
            var submitted = CaptureForumSettingsEdit();
            var updated = await _forumApi.UpdateForumAsync(ServerAddress, _featureAccessToken, settings.ForumId,
                new UpdateForumSettingsRequest(Guid.NewGuid(), settings.Version, ForumGuidelinesDraft,
                    (ForumSortOrder)ForumDefaultSortIndex,
                    string.IsNullOrWhiteSpace(ForumDefaultReaction) ? null : ForumDefaultReaction.Trim(),
                    ForumDefaultArchiveMinutes, tags), _lifetimeToken);
            if (SelectedSummary?.Id != settings.ForumId) return;
            _forumSettings = updated;
            if (IsForumSettingsOpen)
            {
                _forumSettingsEdit = submitted;
                if (CaptureForumSettingsEdit() == submitted) IsForumSettingsOpen = false;
            }
            await ReloadForumAsync();
        });
    }

    [RelayCommand]
    private Task SaveForumPostAsync()
    {
        return RunForumActionAsync(async () =>
        {
            if (_selectedForumPost is not { } post || !CanEditForumPost) return;
            if (!TryReadForumTopicTags(ForumPostEditTags, ForumPostCustomTagDraft, out var tags, out var tagError))
            {
                ForumPostTagError = tagError;
                return;
            }

            var navigation = _forumNavigation.Version;
            var editor = _forumNavigation.EditorVersion;
            var revision = _coordinator.BootstrapRevision;
            var submitted = CaptureForumTopicEdit();
            var preserveThumbnail = submitted.Thumbnail is null or { Preserve: true } ||
                                    submitted.Thumbnail == _forumTopicEdit?.Thumbnail;
            var updated = await _forumApi.UpdateForumPostAsync(ServerAddress, _featureAccessToken, post.Id,
                new UpdateForumPostRequest(Guid.NewGuid(), _forumPostEditVersion ?? post.Version, ForumPostTitle,
                    preserveThumbnail ? null : submitted.Thumbnail?.Id, tags)
                {
                    PreserveThumbnail = preserveThumbnail
                },
                _lifetimeToken);
            if (navigation != _forumNavigation.Version || SelectedSummary?.Id != post.Id) return;
            TryUpdateOpenedForumPost(updated, revision);
            if (editor == _forumNavigation.EditorVersion && IsForumPostEditorOpen)
            {
                _forumPostEditVersion = updated.Version;
                _forumTopicEdit = submitted;
                if (MatchesForumTopicEdit(submitted)) IsForumPostEditorOpen = false;
            }
        });
    }

    [RelayCommand]
    private Task ArchiveForumPostAsync()
    {
        return ChangeForumStateAsync(ForumPostStateAction.Archive);
    }

    [RelayCommand]
    private Task CloseForumPostAsync()
    {
        return ChangeForumStateAsync(ForumPostStateAction.Close);
    }

    [RelayCommand]
    private Task ReopenForumPostAsync()
    {
        if (!CanReopenForumTopic) return Task.CompletedTask;
        return ChangeForumStateAsync(_selectedForumPost is { ArchivedAt: not null, Locked: false }
            ? ForumPostStateAction.Restore : ForumPostStateAction.Open);
    }

    [RelayCommand]
    private Task PinForumPostAsync()
    {
        return ChangeForumStateAsync(_selectedForumPost?.IsPinned == true
            ? ForumPostStateAction.Unpin
            : ForumPostStateAction.Pin);
    }

    private Task ChangeForumStateAsync(ForumPostStateAction action)
    {
        return RunForumActionAsync(async () =>
        {
            if (_selectedForumPost is not { } post) return;
            var navigation = _forumNavigation.Version;
            var revision = _coordinator.BootstrapRevision;
            var updated = await _forumApi.ChangeForumPostStateAsync(ServerAddress, _featureAccessToken, post.Id,
                new ChangeForumPostStateRequest(Guid.NewGuid(), post.Version, action), _lifetimeToken);
            if (navigation == _forumNavigation.Version) TryUpdateOpenedForumPost(updated, revision);
        });
    }

    [ObservableProperty] public partial bool IsForumDeleteConfirmationOpen { get; set; }
    private (Guid Id, long Version, bool ParentArchived, Guid RequestId)? _forumDeleteTarget;

    private bool MatchesForumDeleteTarget() =>
        _forumDeleteTarget is { } target && _selectedForumPost is { } post &&
        target.Id == post.Id && target.Version == post.Version && target.ParentArchived == IsForumParentArchived;

    [RelayCommand]
    private void RequestForumPostDelete()
    {
        if (!CanDeleteForumPost || _selectedForumPost is not { } post) return;
        _forumDeleteTarget = (post.Id, post.Version, IsForumParentArchived, Guid.NewGuid());
        IsForumDeleteConfirmationOpen = true;
    }

    [RelayCommand]
    private void CancelForumPostDelete()
    {
        IsForumDeleteConfirmationOpen = false;
    }

    [RelayCommand]
    private Task DeleteForumPostAsync()
    {
        return RunForumActionAsync(async () =>
        {
            if (!IsForumDeleteConfirmationOpen || !CanDeleteForumPost || !MatchesForumDeleteTarget() ||
                _forumDeleteTarget is not { } target || _selectedForumPost is not { } post) return;
            await _forumApi.DeleteForumPostAsync(ServerAddress, _featureAccessToken, post.Id,
                new DeleteForumPostRequest(target.RequestId, target.Version), _lifetimeToken);
            if (SelectedSummary?.Id != post.Id) return;
            IsForumDeleteConfirmationOpen = false;
            await BackToForumAsync();
        });
    }

}
