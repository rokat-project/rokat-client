namespace Rokat.Client.Core.Transport;

public interface IForumApi
{
    Task DeleteForumAsync(Uri server, string token, Guid forumId, DeleteForumRequest request,
        CancellationToken cancellationToken = default);

    Task<MessageSearchResponse> SearchForumMessagesAsync(Uri server, string token, Guid forumId, string query,
        string? cursor = null, CancellationToken cancellationToken = default);

    Task<ForumSettingsDto> GetForumAsync(Uri server, string token, Guid forumId,
        CancellationToken cancellationToken = default);

    Task<ForumSettingsDto> UpdateForumAsync(Uri server, string token, Guid forumId, UpdateForumSettingsRequest request,
        CancellationToken cancellationToken = default);

    Task<ForumPostPage> GetForumPostsAsync(Uri server, string token, Guid forumId, ForumSortOrder sort,
        bool? archived = false, string? query = null, string? cursor = null,
        string? tag = null, ForumSortDirection direction = ForumSortDirection.Descending,
        CancellationToken cancellationToken = default);

    Task<ForumPostDto> GetForumPostAsync(Uri server, string token, Guid postId,
        CancellationToken cancellationToken = default);

    Task<ForumPostDto> CreateForumPostAsync(Uri server, string token, Guid forumId, CreateForumPostRequest request,
        CancellationToken cancellationToken = default);

    Task<ForumPostDto> UpdateForumPostAsync(Uri server, string token, Guid postId, UpdateForumPostRequest request,
        CancellationToken cancellationToken = default);

    Task<ForumPostDto> ChangeForumPostStateAsync(Uri server, string token, Guid postId,
        ChangeForumPostStateRequest request,
        CancellationToken cancellationToken = default);

    Task DeleteForumPostAsync(Uri server, string token, Guid postId, DeleteForumPostRequest request,
        CancellationToken cancellationToken = default);
}
