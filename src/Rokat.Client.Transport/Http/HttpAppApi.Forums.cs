using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Transports forum settings and cursor pages while reusing the existing message transport for topics.</summary>
public sealed partial class HttpAppApi : IForumApi
{
    public Task DeleteForumAsync(Uri server, string token, Guid forumId, DeleteForumRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token,
            (client, ct) => client.DeleteForumAsync(request, forumId, ct), cancellationToken);
    }

    public Task<ForumSettingsDto> GetForumAsync(Uri server, string token, Guid forumId,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token, (client, ct) => client.GetForumSettingsAsync(forumId, ct),
            cancellationToken, MaximumTextHistoryResponseBytes);
    }

    public Task<ForumSettingsDto> UpdateForumAsync(Uri server, string token, Guid forumId,
        UpdateForumSettingsRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token,
            (client, ct) => client.UpdateForumSettingsAsync(request, forumId, ct),
            cancellationToken, MaximumTextHistoryResponseBytes);
    }

    public Task<ForumPostPage> GetForumPostsAsync(Uri server, string token, Guid forumId, ForumSortOrder sort,
        bool? archived = false, string? query = null, string? cursor = null,
        string? tag = null, ForumSortDirection direction = ForumSortDirection.Descending,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token,
            (client, ct) => client.ListForumPostsAsync(forumId, sort.ToString(), direction.ToString(),
                string.IsNullOrWhiteSpace(query) ? null : query, string.IsNullOrWhiteSpace(tag) ? null : tag,
                archived, cursor, 30, ct), cancellationToken, MaximumTextHistoryResponseBytes);
    }

    public Task<ForumPostDto> GetForumPostAsync(Uri server, string token, Guid postId,
        CancellationToken cancellationToken = default)
    {
        return GetForumPostWithRetryAsync(server, token, postId, cancellationToken);
    }

    private async Task<ForumPostDto> GetForumPostWithRetryAsync(Uri server, string token, Guid postId,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await InvokeAuthenticatedAsync(server, token,
                    (client, ct) => client.GetForumPostAsync(postId, ct), deadline.Token,
                    MaximumTextHistoryResponseBytes, callerOwnsRetry: true).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                throw new AppApiException(AppApiError.Timeout);
            }
            catch (Exception error) when (IsForumPostReadTransient(error) && attempt < 2)
            {
                var backoff = TimeSpan.FromMilliseconds(250 * (1 << attempt));
                var retryAfter = (error as AppApiException)?.RetryAfter;
                var delay = ApiRetryDelay.GetMinimumDelay(backoff, retryAfter);
                try
                {
                    await Task.Delay(delay, deadline.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new AppApiException(AppApiError.Timeout);
                }
            }
        }
    }

    private static bool IsForumPostReadTransient(Exception error) => error is
        AppApiException { Code: AppApiError.Timeout or AppApiError.Unreachable } or
        AppApiException { StatusCode: 408 or >= 500 } or AppApiException { IsRateLimited: true } or
        HttpRequestException or IOException;

    public Task<ForumPostDto> CreateForumPostAsync(Uri server, string token, Guid forumId,
        CreateForumPostRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token,
            (client, ct) => client.CreateForumPostAsync(request, forumId, ct),
            cancellationToken, MaximumTextHistoryResponseBytes);
    }

    public Task<ForumPostDto> UpdateForumPostAsync(Uri server, string token, Guid postId,
        UpdateForumPostRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token, (client, ct) => client.UpdateForumPostAsync(request, postId, ct),
            cancellationToken, MaximumTextHistoryResponseBytes);
    }

    public Task<ForumPostDto> ChangeForumPostStateAsync(Uri server, string token, Guid postId,
        ChangeForumPostStateRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token,
            (client, ct) => client.ChangeForumPostStateAsync(request, postId, ct),
            cancellationToken, MaximumTextHistoryResponseBytes);
    }

    public Task DeleteForumPostAsync(Uri server, string token, Guid postId, DeleteForumPostRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token,
            (client, ct) => client.DeleteForumPostAsync(request, postId, ct), cancellationToken);
    }
}
