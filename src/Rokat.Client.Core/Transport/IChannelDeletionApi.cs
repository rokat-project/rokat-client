namespace Rokat.Client.Core.Transport;

/// <summary>Deletes channels from either editor using the current profile and the displayed revision.</summary>
public interface IChannelDeletionApi
{
    Task DeleteChannelAsync(Uri server, string token, Guid channelId, DeleteChannelRequest request,
        CancellationToken cancellationToken = default);

    Task DeleteForumAsync(Uri server, string token, Guid forumId, DeleteForumRequest request,
        CancellationToken cancellationToken = default);
}
