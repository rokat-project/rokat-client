using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Transfers authenticated partial profile updates and bounded profile images.</summary>
public sealed partial class HttpAppApi
{
    public async Task<ProfileDto> GetProfileAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default)
    {
        return ValidateProfile(await InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, token) => client.GetApiV1ProfileAsync(token), cancellationToken).ConfigureAwait(false));
    }

    public async Task<ProfileDto> UpdateProfileAsync(Uri serverAddress, string accessToken, ProfileUpdate update,
        CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        ArgumentNullException.ThrowIfNull(update);
        ValidateProfileUpdate(update);
        var response = await SendProfileUpdateAsync(serverAddress, accessToken, update, cancellationToken)
            .ConfigureAwait(false);
        return ValidateProfile(Deserialize<ProfileDto>(response));
    }

    public Task<ProfileAvatarContent?> GetAvatarAsync(Uri serverAddress, string accessToken, Guid userId, long version,
        CancellationToken cancellationToken = default)
    {
        if (userId == Guid.Empty || version < 0) throw new ArgumentException("Invalid avatar identity.");
        var path = ProtocolConstants.UserAvatarPath.Replace("{userId}", userId.ToString("D"), StringComparison.Ordinal)
                   + "?version=" + version.ToString(CultureInfo.InvariantCulture);
        return GetProfileImageAsync(serverAddress, path, accessToken, AvatarConstants.MaximumUploadBytes, "Avatar",
            cancellationToken);
    }

    public Task<ProfileAvatarContent?> GetBannerAsync(Uri serverAddress, string accessToken, Guid userId, long version,
        CancellationToken cancellationToken = default)
    {
        if (userId == Guid.Empty || version < 0) throw new ArgumentException("Invalid banner identity.");
        var path = ProtocolConstants.UserBannerPath.Replace("{userId}", userId.ToString("D"), StringComparison.Ordinal)
                   + "?version=" + version.ToString(CultureInfo.InvariantCulture);
        return GetProfileImageAsync(serverAddress, path, accessToken, ProfileConstants.MaximumBannerUploadBytes, "Banner",
            cancellationToken);
    }

    public async Task<MemberCardDto> GetMemberCardAsync(Uri serverAddress, string accessToken, Guid userId,
        CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        if (userId == Guid.Empty) throw new ArgumentException("User identifier is required.", nameof(userId));
        var value = await InvokeGeneratedAsync(serverAddress, accessToken,
                (client, token) => client.GetApiV1UsersUserIdCardAsync(userId, token), cancellationToken, 256 * 1024)
            .ConfigureAwait(false);
        if (value.UserId != userId || string.IsNullOrWhiteSpace(value.DisplayName) || value.DisplayName.Length > 128 ||
            value.Roles is null || value.AvatarVersion < 0 || value.BannerVersion < 0 || value.ProfileVersion < 0 ||
            !Enum.IsDefined(value.Presence))
            throw new AppApiException(AppApiError.InvalidResponse);
        return value;
    }

    private async Task<ProfileAvatarContent?> GetProfileImageAsync(Uri serverAddress, string path,
        string accessToken, int maximumBytes, string stage, CancellationToken cancellationToken)
    {
        ValidateAddress(serverAddress);
        ValidateAccessToken(accessToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var started = Stopwatch.GetTimestamp();
        int? statusCode = null;
        string? requestId = null;
        try
        {
            using var response = await ReadReadyImageAsync(new Uri(serverAddress, path), accessToken,
                null, false, timeout.Token).ConfigureAwait(false);
            statusCode = (int)response.StatusCode;
            requestId = ReadResponseRequestId(response);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            var bytes = await ReadBoundedAsync(response,
                response.IsSuccessStatusCode ? maximumBytes : MaximumResponseBytes, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw CreateResponseError(response, bytes, false);

            var mime = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (!IsAvatarContentType(mime) || bytes.Length == 0)
                throw new AppApiException(AppApiError.InvalidResponse);
            return new ProfileAvatarContent(mime, bytes.ToArray());
        }
        catch (Exception error) when (error is HttpRequestException or IOException)
        {
            var translated = new AppApiException(AppApiError.Unreachable);
            if (!cancellationToken.IsCancellationRequested)
                ReportAssetReadFailure(translated, stage, started, statusCode, requestId, diagnosticSource: error);
            throw translated;
        }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            var translated = new AppApiException(AppApiError.Timeout);
            ReportAssetReadFailure(translated, stage, started, statusCode, requestId, diagnosticSource: error);
            throw translated;
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested && error is not OutOfMemoryException)
        {
            ReportAssetReadFailure(error, stage, started, statusCode, requestId);
            throw;
        }
    }

    private static bool IsAvatarContentType(string value)
    {
        return value is "image/png" or "image/jpeg" or "image/webp" or "image/gif";
    }

    private async Task<ReadOnlyMemory<byte>> SendProfileUpdateAsync(Uri serverAddress, string accessToken,
        ProfileUpdate update,
        CancellationToken cancellationToken)
    {
        ValidateAddress(serverAddress);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var request =
            new HttpRequestMessage(HttpMethod.Put, new Uri(serverAddress, ProtocolConstants.ProfilePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(update.RequestId.ToString("D")), "requestId");
        if (update.ExpectedProfileVersion is { } version)
            form.Add(new StringContent(version.ToString(CultureInfo.InvariantCulture)), "expectedProfileVersion");
        if (update.DisplayName is not null) form.Add(new StringContent(update.DisplayName), "displayName");
        if (update.RemoveAvatar) form.Add(new StringContent("true"), "removeAvatar");
        if (update.RemoveBanner) form.Add(new StringContent("true"), "removeBanner");
        if (update.AboutMe is not null) form.Add(new StringContent(update.AboutMe), "aboutMe");
        if (update.CustomStatus is not null) form.Add(new StringContent(update.CustomStatus), "customStatus");
        if (update.AccentColor is not null) form.Add(new StringContent(update.AccentColor), "accentColor");
        if (update.Links is not null) form.Add(new StringContent(GeneratedApiJson.Serialize(update.Links)), "links");
        if (update.AvatarCrop is not null)
            form.Add(new StringContent(GeneratedApiJson.Serialize(update.AvatarCrop)), "avatarCrop");
        if (update.BannerCrop is not null)
            form.Add(new StringContent(GeneratedApiJson.Serialize(update.BannerCrop)), "bannerCrop");
        if (update.Banner is { } banner)
        {
            var content = new ByteArrayContent(banner.Bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue(banner.ContentType);
            form.Add(content, "banner", "banner");
        }

        if (update.Avatar is { } avatar)
        {
            var content = new ByteArrayContent(avatar.Bytes);
            content.Headers.ContentType = new MediaTypeHeaderValue(avatar.ContentType);
            form.Add(content, "avatar", "avatar");
        }

        request.Content = form;
        return await ExecuteRequestAsync(request, httpClient, timeout.Token, cancellationToken).ConfigureAwait(false);
    }

    private static void ValidateProfileUpdate(ProfileUpdate update)
    {
        if (update.RequestId == Guid.Empty || !update.HasChanges || update.ExpectedProfileVersion < 0 ||
            (update.Avatar is not null && update.RemoveAvatar))
            throw new ArgumentException("The profile update request is invalid.", nameof(update));
        if (update.DisplayName is not null &&
            (string.IsNullOrWhiteSpace(update.DisplayName) || update.DisplayName.Trim().Length > 128))
            throw new ArgumentException("The profile display name is invalid.", nameof(update));
        if (update.Avatar is { } avatar && (!IsAvatarContentType(avatar.ContentType) ||
                                            avatar.Bytes.Length is 0 or > AvatarConstants.MaximumUploadBytes))
            throw new ArgumentException("Invalid avatar image.", nameof(update));
        if ((update.Banner is { } banner && (!IsAvatarContentType(banner.ContentType) ||
                                             banner.Bytes.Length is 0 or > ProfileConstants
                                                 .MaximumBannerUploadBytes)) ||
            (update.Banner is not null && update.RemoveBanner))
            throw new ArgumentException("Invalid banner image.", nameof(update));
    }

    private static ProfileDto ValidateProfile(ProfileDto value)
    {
        if (value.UserId == Guid.Empty || string.IsNullOrWhiteSpace(value.DisplayName) ||
            value.DisplayName.Length > 128 || value.AvatarVersion < 0 || value.BannerVersion < 0 ||
            value.ProfileVersion < 0 || value.DecorationExpiredVersion < 0 ||
            value.DecorationExpiredVersion >= value.ProfileVersion || !Enum.IsDefined(value.Presence) ||
            !Enum.IsDefined(value.SelectedPresence) || value.SelectedPresence == PresenceStatus.Offline)
            throw new AppApiException(AppApiError.InvalidResponse);
        return value;
    }
}
