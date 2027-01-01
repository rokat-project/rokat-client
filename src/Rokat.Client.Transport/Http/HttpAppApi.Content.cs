using System.Net.Http.Headers;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Streams private text previews through HTTP without putting file contents into application events.</summary>
public sealed partial class HttpAppApi : IFileContentApi
{
    public async Task ReadFileContentAsync(Uri serverAddress, string accessToken, Guid id, bool attachment,
        int? maximumLines, Stream destination, CancellationToken cancellationToken)
    {
        ValidateAddress(serverAddress);
        ValidateAccessToken(accessToken);
        if (id == Guid.Empty ||
            maximumLines is not null and not FileContentKinds.CollapsedLines and not FileContentKinds.ExpandedLines)
            throw new ArgumentException("Invalid file content request.");
        var path = attachment
            ? $"/api/v1/files/attachments/{id:D}/content"
            : $"{ProtocolConstants.FileCatalogPath}/{id:D}/content";
        if (maximumLines is { } lines) path += $"?lines={lines}";
        await ReadFileContentCoreAsync(new Uri(serverAddress, path), accessToken, maximumLines, destination,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ReadFileContentCoreAsync(Uri sourceUri, string accessToken, int? maximumLines,
        Stream destination, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, sourceUri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw await FileResponseErrorAsync(response, cancellationToken).ConfigureAwait(false);
        if (response.Content.Headers.ContentType?.MediaType != "text/plain")
            throw new AppApiException(AppApiError.InvalidResponse);
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        if (maximumLines is null)
        {
            await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var buffer = new byte[16 * 1024];
            var total = 0;
            while (true)
            {
                var count = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (count == 0) break;
                total += count;
                if (total > FileContentKinds.MaximumExcerptCharacters * 4 + 4)
                    throw new AppApiException(AppApiError.InvalidResponse);
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
