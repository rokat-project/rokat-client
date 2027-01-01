using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Transports bounded message search pages and validates server-provided references.</summary>
public sealed partial class HttpAppApi
{
    public Task<MessageSearchResponse> SearchMessagesAsync(Uri serverAddress, string accessToken,
        string query, string? cursor = null, CancellationToken cancellationToken = default)
    {
        return SearchMessagesCoreAsync(serverAddress, accessToken, query, cursor, null, cancellationToken);
    }

    public Task<MessageSearchResponse> SearchForumMessagesAsync(Uri server, string token, Guid forumId, string query,
        string? cursor = null, CancellationToken cancellationToken = default)
    {
        return SearchMessagesCoreAsync(server, token, query, cursor, forumId, cancellationToken);
    }

    private async Task<MessageSearchResponse> SearchMessagesCoreAsync(Uri serverAddress, string accessToken,
        string query, string? cursor, Guid? forumId, CancellationToken cancellationToken)
    {
        var page = await InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1MessagesSearchAsync(query, forumId, cursor, ct), cancellationToken,
            256 * 1024).ConfigureAwait(false);
        if (page.Messages is null || page.Messages.Count > 30 ||
            page.IsComplete != page.NextCursor is null ||
            (page.NextCursor is { } next && (next.Length is 0 or > 160 || next == cursor ||
                                             next.Any(character =>
                                                 !char.IsAsciiLetterOrDigit(character) &&
                                                 character is not ('-' or '_')))) ||
            page.Messages.Any(message => message is null || message.MessageId == Guid.Empty ||
                                                                       message.ChannelId == Guid.Empty ||
                                                                       string.IsNullOrWhiteSpace(message.ChannelName) ||
                                                                       (message.ForumId.HasValue
                                                                           ? message.ChannelName.EnumerateRunes().Count() > 100
                                                                           : message.ChannelName.Length > 128) || message.AuthorDisplayName is null ||
                                                                       message.AuthorDisplayName.Length > 128 || message.Preview is null ||
                                                                       message.Preview.Length > 304) ||
            page.Messages.Select(message => message.MessageId).Distinct().Count() != page.Messages.Count)
            throw new AppApiException(AppApiError.InvalidResponse);
        return page;
    }
}
