using System.Net.Http.Headers;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Transfers the bounded, server-local custom emoji catalog and its checked image content.</summary>
public sealed partial class HttpAppApi : IServerEmojiApi
{
    public Task<ServerEmojiCatalogDto> GetServerEmojisAsync(Uri server, string token,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token, (client, ct) => client.ListServerEmojisAsync(ct),
            cancellationToken,
            8 * 1024 * 1024);
    }

    public Task<ServerEmojiDto> UploadServerEmojiAsync(Uri server, string token, UploadServerEmojiRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token, (client, ct) => client.UploadServerEmojiAsync(request, ct),
            cancellationToken, 8 * 1024 * 1024);
    }

    public Task<ServerEmojiDto> RenameServerEmojiAsync(Uri server, string token, Guid id, RenameServerEmojiRequest request,
        CancellationToken cancellationToken = default)
    {
        return InvokeAuthenticatedAsync(server, token, (client, ct) => client.RenameServerEmojiAsync(request, id, ct),
            cancellationToken);
    }

    public async Task DeleteServerEmojiAsync(Uri server, string token, Guid id, DeleteServerEmojiRequest request,
        CancellationToken cancellationToken = default)
    {
        await InvokeAuthenticatedAsync(server, token, (client, ct) => client.DeleteServerEmojiAsync(request, id, ct),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<byte[]> ReadServerEmojiAsync(Uri server, string token, Guid id,
        CancellationToken cancellationToken = default)
    {
        ValidateAddress(server);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Get,
            new Uri(server, $"/api/v1/emojis/{id:D}/content"));
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return (await ExecuteRequestAsync(request, httpClient, timeout.Token, cancellationToken,
            ServerEmojiLimits.MaximumUploadBytes, clockAddress: server).ConfigureAwait(false)).ToArray();
    }
}
