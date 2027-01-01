using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Confirms permanent forum deletion and retires its visible list after the server commit.</summary>
public sealed partial class TextChatViewModel
{
    [ObservableProperty] public partial bool IsForumChannelDeleteConfirmationOpen { get; set; }

    [RelayCommand]
    private void RequestForumDelete()
    {
        if (CanEditForumSettings) IsForumChannelDeleteConfirmationOpen = true;
    }

    [RelayCommand]
    private void CancelForumDelete()
    {
        IsForumChannelDeleteConfirmationOpen = false;
    }

    [RelayCommand]
    private Task DeleteForumAsync()
    {
        return RunForumActionAsync(async () =>
        {
            if (!CanEditForumSettings || SelectedSummary is not { } forum) return;
            await _forumApi.DeleteForumAsync(ServerAddress, _featureAccessToken, forum.Id,
                new DeleteForumRequest(Guid.NewGuid(), forum.Version), _lifetimeToken);
            _forumDrafts.Remove(forum.Id);
            _forumSubmissions.Remove(forum.Id);
            if (SelectedSummary?.Id != forum.Id)
            {
                await _coordinator.RefreshAsync(_lifetimeToken);
                return;
            }

            _forumSelection = null;
            _forumList.Invalidate();
            ForumPosts.Clear();
            ForumGuidelines = string.Empty;
            IsForumChannelDeleteConfirmationOpen = false;
            IsForumSettingsOpen = false;
            await _coordinator.RefreshAsync(_lifetimeToken);
        });
    }
}
