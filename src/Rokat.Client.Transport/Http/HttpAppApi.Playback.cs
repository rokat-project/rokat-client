using System.Net;
using System.Net.Http.Headers;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Reads strictly bounded file ranges through the application transport, keeping credentials out of LibVLC.</summary>
public sealed partial class HttpAppApi : IConditionalFilePlaybackApi
{
    public async Task<int> ReadFileRangeAsync(Uri serverAddress, string accessToken, Guid id, bool attachment,
        long totalLength, long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        var response = await ReadFileRangeCoreAsync(Original(serverAddress, accessToken, id, attachment), accessToken,
            totalLength, offset, destination, cancellationToken).ConfigureAwait(false);
        return response.Count;
    }

    public Task<FilePrefixResponse> ReadFilePrefixAsync(Uri serverAddress, string accessToken, Guid id, bool attachment,
        long totalLength, Memory<byte> destination, string? entityTag, CancellationToken cancellationToken) =>
        ReadFileRangeCoreAsync(Original(serverAddress, accessToken, id, attachment), accessToken, totalLength, 0,
            destination, cancellationToken, entityTag);

    private static Uri Original(Uri serverAddress, string accessToken, Guid id, bool attachment)
    {
        ValidateAddress(serverAddress);
        ValidateAccessToken(accessToken);
        if (id == Guid.Empty) throw new ArgumentException("Invalid file reference.");
        var path = attachment ? $"/api/v1/files/attachments/{id:D}" : $"{ProtocolConstants.FileCatalogPath}/{id:D}";
        return new Uri(serverAddress, path + "/download");
    }

    private async Task<FilePrefixResponse> ReadFileRangeCoreAsync(Uri source, string accessToken, long totalLength,
        long offset, Memory<byte> destination, CancellationToken cancellationToken, string? entityTag = null)
    {
        var count = destination.Length;
        if (offset < 0 || count <= 0 || count > FilePlaybackStream.MaximumRangeBytes ||
            totalLength < count || offset > totalLength - count)
            throw new ArgumentException("Invalid video range.");
        using var request = new HttpRequestMessage(HttpMethod.Get, source);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Range = new RangeHeaderValue(offset, offset + count - 1);
        if (entityTag is not null)
            request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(entityTag));
        using var response = await httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        var version = response.Headers.CacheControl?.NoStore == true ? null : response.Headers.ETag?.ToString();
        if (response.StatusCode == HttpStatusCode.NotModified)
        {
            if (entityTag is null || version != entityTag)
                throw new AppApiException(AppApiError.InvalidResponse);
            return new FilePrefixResponse(0, version);
        }
        if (!response.IsSuccessStatusCode)
            throw await FileResponseErrorAsync(response, cancellationToken).ConfigureAwait(false);
        var range = response.Content.Headers.ContentRange;
        if (response.StatusCode != HttpStatusCode.PartialContent || range?.Unit != "bytes" ||
            range.From != offset || range.To != offset + count - 1 || range.Length != totalLength ||
            response.Content.Headers.ContentLength != count)
            throw new AppApiException(AppApiError.InvalidResponse);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await stream.ReadExactlyAsync(destination, cancellationToken).ConfigureAwait(false);
        // A valid EOF probe writes nothing. A malformed response can overwrite
        // this byte only on an error path, when the caller discards the refill.
        return await stream.ReadAsync(destination[..1], cancellationToken).ConfigureAwait(false) == 0
            ? new FilePrefixResponse(count, version)
            : throw new AppApiException(AppApiError.InvalidResponse);
    }
}
