namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Adapts the forum list session to the desktop bindings and server services.</summary>
public sealed partial class TextChatViewModel : IForumListView
{
    Guid? IForumListView.CurrentForumId => IsForumList ? SelectedSummary?.Id : null;
    Guid? IForumListView.ReadableForumId =>
        IsForumList && SelectedSummary is { CanRead: true } forum ? forum.Id : null;
    Guid? IForumListView.SettingsForumId => _forumSettings?.ForumId;
    CancellationToken IForumListView.Lifetime => _lifetimeToken;
    bool IForumListView.IsLoading => IsForumLoading;
    bool IForumListView.IsBusy => IsForumBusy;
    bool IForumListView.IsReadable(Guid forumId) => _coordinator.IsChannelReadable(forumId);
    Task<ForumSettingsDto> IForumListView.ReadSettingsAsync(Guid forumId, CancellationToken token) =>
        _forumApi.GetForumAsync(ServerAddress, _featureAccessToken, forumId, token);
    Task<ForumPostPage> IForumListView.ReadPageAsync(Guid forumId, string? cursor, CancellationToken token) =>
        ReadForumPageAsync(forumId, cursor, token);

    void IForumListView.BeginRefresh()
    {
        ErrorText = string.Empty;
        IsForumLoading = true;
        IsForumListLoadFailed = false;
    }

    void IForumListView.EndRefresh() => IsForumLoading = false;

    void IForumListView.ReportError(Exception error, bool accessLost)
    {
        if (accessLost) ForumPosts.Clear();
        IsForumListLoadFailed = true;
        SetActionError(error);
    }

    void IForumListView.ApplyDefaults(ForumSettingsDto settings) => ApplyForumListDefaults(settings);

    void IForumListView.ReplacePage(ForumPageResult result, ForumSettingsDto? settings)
    {
        if (settings is not null) ApplyForumListSettings(settings);
        ApplyForumFilterTags(result.FirstPage);
        ApplyForumPosts(result.Posts, replace: true);
    }

    void IForumListView.AppendPosts(IEnumerable<ForumPostDto> posts) => ApplyForumPosts(posts, replace: false);

    void IForumListView.NotifyPagination()
    {
        OnPropertyChanged(nameof(HasMoreForumPosts));
        OnPropertyChanged(nameof(ShowForumEmpty));
    }

    void IForumListView.NotifySettingsAvailable() => OnPropertyChanged(nameof(CanOpenForumSettings));
}
