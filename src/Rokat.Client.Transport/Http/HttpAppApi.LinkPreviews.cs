using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Retrieves validated link cards and bounded JPEG previews without contacting external websites.</summary>
public sealed partial class HttpAppApi : ILinkPreviewApi
{
    private const int MaximumLinkPreviewResponseBytes = 128 * 1024;

    public async Task<IReadOnlyList<LinkPreviewDto>> GetMessageLinkPreviewsAsync(Uri serverAddress,
        string accessToken, Guid channelId, Guid messageId, CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        ValidateMessageIds(channelId, messageId);
        var result = await InvokeGeneratedAsync(serverAddress, accessToken,
            (client, token) => client.GetApiV1ChannelsChannelIdGuidMessagesMessageIdGuidLinkPreviewsAsync(channelId,
                messageId, token), cancellationToken, MaximumLinkPreviewResponseBytes).ConfigureAwait(false);
        if (result.Previews is null || result.Previews.Count > LinkPreviewLimits.MaximumPreviews)
            throw new AppApiException(AppApiError.InvalidResponse);

        var urls = new HashSet<string>(StringComparer.Ordinal);
        return result.Previews.Any(preview => preview is null || !IsPreviewUrl(preview.Url) || !urls.Add(preview.Url) ||
                preview.SiteName?.Length > LinkPreviewLimits.MaximumSiteNameLength ||
                preview.Title?.Length > LinkPreviewLimits.MaximumTitleLength ||
                preview.Description?.Length > LinkPreviewLimits.MaximumDescriptionLength)
            ? throw new AppApiException(AppApiError.InvalidResponse)
            : result.Previews;
    }

    public async Task<byte[]?> ReadMessageLinkPreviewImageAsync(Uri serverAddress, string accessToken,
        Guid channelId, Guid messageId, int index, string url, CancellationToken cancellationToken = default)
    {
        ValidateAddress(serverAddress);
        ValidateAccessToken(accessToken);
        if (index is < 0 or >= LinkPreviewLimits.MaximumPreviews || !IsPreviewUrl(url))
            throw new ArgumentException("Invalid link preview image identity.");
        var path = MessagePath(channelId, messageId) + $"/link-previews/{index}/image?url={Uri.EscapeDataString(url)}";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(serverAddress, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var started = Stopwatch.GetTimestamp();
        int? statusCode = null;
        string? requestId = null;
        try
        {
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            statusCode = (int)response.StatusCode;
            requestId = ReadResponseRequestId(response);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
                throw await FileResponseErrorAsync(response, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentType?.MediaType != "image/jpeg")
                throw new AppApiException(AppApiError.InvalidResponse);
            await using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            return await ReadImageContentAsync(source, response.Content.Headers.ContentLength,
                LinkPreviewLimits.MaximumImageBytes, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is not OutOfMemoryException)
        {
            ReportAssetReadFailure(error, "LinkPreview", started, statusCode, requestId, channelId);
            throw;
        }
    }

    private static bool IsPreviewUrl(string? value)
    {
        return value is { Length: > 0 and <= LinkPreviewLimits.MaximumUrlLength } &&
               Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" &&
               string.IsNullOrEmpty(uri.UserInfo);
    }
}
