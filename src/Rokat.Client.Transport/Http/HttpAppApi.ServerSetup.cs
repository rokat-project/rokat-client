using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Transports creator-only server setup operations and bounded image previews.</summary>
public sealed partial class HttpAppApi : IServerSetupApi
{
    public Task<ServerSetupDraftDto> GetServerSetupAsync(Uri address, string accessToken,
        CancellationToken cancellationToken)
    {
        return InvokeAuthenticatedAsync(address, accessToken,
            (client, token) => client.GetApiV1ServerSetupAsync(token), cancellationToken);
    }

    public Task<ServerSetupDraftDto> SaveServerSetupAsync(Uri address, string accessToken,
        SaveServerSetupDraftRequest draft, CancellationToken cancellationToken)
    {
        return InvokeAuthenticatedAsync(address, accessToken,
            (client, token) => client.PutApiV1ServerSetupAsync(draft, token), cancellationToken);
    }

    public async Task<CompleteServerSetupResponse> CompleteServerSetupAsync(Uri address, string accessToken,
        long revision, CancellationToken cancellationToken)
    {
        var result = await InvokeAuthenticatedAsync(address, accessToken,
            (client, token) => client.PostApiV1ServerSetupCompleteAsync(new CompleteServerSetupRequest(revision),
                token), cancellationToken).ConfigureAwait(false);
        if (result.FirstTextChannelId == Guid.Empty || result.ServerInfo is null ||
            result.ServerInfo.InstanceId == Guid.Empty || result.ServerInfo.SetupRequired ||
            string.IsNullOrWhiteSpace(result.ServerInfo.Name))
            throw new AppApiException(AppApiError.InvalidResponse);
        return result;
    }

    public async Task<ServerSetupDraftDto> UploadServerSetupImageAsync(Uri address, string accessToken, string kind,
        string filePath, long revision, CancellationToken cancellationToken)
    {
        ValidateAddress(address);
        ValidateAccessToken(accessToken);
        var path = ServerSetupImagePath(kind);
        var contentType = Path.GetExtension(filePath).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            _ => throw new AppApiException(AppApiError.RequestFailed, "InvalidImage")
        };
        var maximumBytes =
            kind == "icon" ? AvatarConstants.MaximumUploadBytes : ServerAppearanceLimits.BannerUploadBytes;
        await using var source = File.OpenRead(filePath);
        if (source.Length > maximumBytes)
            throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.FileTooLarge);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var request = new HttpRequestMessage(HttpMethod.Put,
            new Uri(address, path + "?revision=" + revision.ToString(CultureInfo.InvariantCulture)));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var content = new StreamContent(source);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        var form = new MultipartFormDataContent();
        form.Add(content, "file", kind);
        request.Content = form;
        var response = await ExecuteRequestAsync(request, httpClient, timeout.Token, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            return GeneratedApiJson.Deserialize<ServerSetupDraftDto>(response.Span) ??
                   throw new AppApiException(AppApiError.InvalidResponse);
        }
        catch (JsonException)
        {
            throw new AppApiException(AppApiError.InvalidResponse);
        }
    }

    public Task<ServerSetupDraftDto> RemoveServerSetupImageAsync(Uri address, string accessToken, string kind,
        long revision, CancellationToken cancellationToken)
    {
        return InvokeAuthenticatedAsync(address, accessToken,
            (client, token) => client.DeleteApiV1ServerSetupImagesKindAsync(revision, kind, token), cancellationToken);
    }

    public async Task<Stream?> GetServerSetupImageAsync(Uri address, string accessToken, string path,
        CancellationToken cancellationToken)
    {
        ValidateAddress(address);
        ValidateAccessToken(accessToken);
        var imagePath = path.Split('?', 2)[0];
        if (imagePath != ServerSetupImagePath("icon") && imagePath != ServerSetupImagePath("banner"))
            throw new AppApiException(AppApiError.InvalidResponse);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(address, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var response = await ExecuteRequestAsync(request, httpClient, timeout.Token, cancellationToken,
            ServerAppearanceLimits.BannerUploadBytes).ConfigureAwait(false);
        return new MemoryStream(response.ToArray(), writable: false);
    }

    public async Task<ProfileCropDto> GetServerSetupImageCropAsync(Uri address, string accessToken, string kind,
        CancellationToken cancellationToken)
    {
        try
        {
            var crop = await InvokeAuthenticatedAsync(address, accessToken,
                (client, token) => client.GetApiV1ServerSetupImagesKindCropAsync(kind, token), cancellationToken)
                .ConfigureAwait(false);
            return ServerBannerCropPolicy.IsValid(crop)
                ? crop
                : throw new AppApiException(AppApiError.InvalidResponse);
        }
        catch (AppApiException exception) when (exception.StatusCode == (int)System.Net.HttpStatusCode.NotFound)
        {
            return new ProfileCropDto();
        }
    }

    public Task<ServerSetupDraftDto> SaveServerSetupImageCropAsync(Uri address, string accessToken, string kind,
        ProfileCropDto crop, long revision, CancellationToken cancellationToken)
    {
        return InvokeAuthenticatedAsync(address, accessToken,
            (client, token) => client.PutApiV1ServerSetupImagesKindCropAsync(revision, crop, kind, token),
            cancellationToken);
    }

    private static string ServerSetupImagePath(string kind) => kind switch
    {
        "icon" or "banner" => ProtocolConstants.ServerSetupImagesPath.Replace("{kind}", kind, StringComparison.Ordinal),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
