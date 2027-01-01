using System.Text.Json;
using Rokat.Client.Core.News;
using Rokat.Client.Core.Localization;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Reads a versioned static public JSON feed from the configured Rokat HTTPS endpoint.</summary>
public sealed class OfficialNewsHttpSource(HttpClient httpClient, Uri address, string? cachePath = null) : IOfficialNewsSource
{
    private const int MaximumBytes = 2 * 1024 * 1024;

    public static bool IsSupportedAddress(Uri address) => address.IsAbsoluteUri &&
                                                          address.Scheme == Uri.UriSchemeHttps && !address.IsLoopback &&
                                                          string.IsNullOrEmpty(address.UserInfo) &&
                                                          ServerAddressPolicy.IsSupportedHost(address);

    public async Task<IReadOnlyList<NewsItem>> ReadAsync(string language, CancellationToken cancellationToken) =>
        (await ReadResultAsync(language, cancellationToken).ConfigureAwait(false)).Items;

    public async Task<OfficialNewsReadResult> ReadResultAsync(string language, CancellationToken cancellationToken)
    {
        if (!IsSupportedAddress(address)) throw new AppApiException(AppApiError.InvalidAddress);
        var locale = ClientLanguage.Normalize(language);
        var localizedAddress = WithLanguage(address, locale);
        // The request URL includes the locale, preventing reuse of pre-language or other-language cache files.
        var path = cachePath is null ? null : cachePath + "." + Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(localizedAddress.AbsoluteUri))) + ".json";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        int? statusCode = null;
        string? requestId = null;
        try
        {
            using var response = await httpClient.GetAsync(localizedAddress, HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            statusCode = (int)response.StatusCode;
            requestId = HttpAppApi.ReadResponseRequestId(response);
            cancellationToken.ThrowIfCancellationRequested();
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                if (path is null) return new([], IsCurrent: true);
                try { File.Delete(path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                return new([], IsCurrent: true);
            }
            response.EnsureSuccessStatusCode();
            var body = await HttpAppApi.ReadBoundedAsync(response, MaximumBytes, timeout.Token).ConfigureAwait(false);
            var items = Parse(body, locale);
            cancellationToken.ThrowIfCancellationRequested();
            if (path is null) return new(items, IsCurrent: true);

            try
            {
                var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                try
                {
                    await File.WriteAllBytesAsync(temporary, body.ToArray(), timeout.Token).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(temporary, path, true);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            return new(items, IsCurrent: true);
        }
        catch (JsonException)
        {
            throw Failure(AppApiError.InvalidResponse);
        }
        catch (AppApiException error) when (error.StatusCode is null && statusCode is not null)
        {
            throw new AppApiException(error.Code, error.ServerCode, requestId, statusCode)
            { IsResponseTooLarge = error.IsResponseTooLarge };
        }
        catch (Exception exception) when (exception is IOException ||
            exception is HttpRequestException
            {
                StatusCode: null or System.Net.HttpStatusCode.RequestTimeout or
                System.Net.HttpStatusCode.TooManyRequests
            } ||
            exception is HttpRequestException httpError && (int?)httpError.StatusCode >= 500)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(await ReadCacheAsync(path, locale, cancellationToken).ConfigureAwait(false)
                ?? throw Failure(AppApiError.Unreachable), IsCurrent: false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(await ReadCacheAsync(path, locale, cancellationToken).ConfigureAwait(false)
                ?? throw Failure(AppApiError.Timeout), IsCurrent: false);
        }

        catch (HttpRequestException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw Failure(AppApiError.RequestFailed);
        }

        AppApiException Failure(AppApiError code) => new(code, requestId: requestId, statusCode: statusCode);
    }

    private static async Task<IReadOnlyList<NewsItem>?> ReadCacheAsync(string? path, string locale, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (path is null) return null;
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > MaximumBytes) return null;
            var bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return bytes.Length <= MaximumBytes ? Parse(bytes, locale) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or AppApiException)
        {
            return null;
        }
    }

    private static IReadOnlyList<NewsItem> Parse(ReadOnlyMemory<byte> body, string locale)
    {
        var document = GeneratedApiJson.Deserialize<OfficialNewsDocument>(body.Span);
        if (document is not { Version: 1, Items.Length: <= 50 } ||
            document.Items.Any(item => item is null || item.Id == Guid.Empty || item.Activity is not null ||
                               string.IsNullOrWhiteSpace(item.Title) || item.Title.Length > 120 ||
                               string.IsNullOrWhiteSpace(item.Body) || item.Body.Length > 4000 ||
                               item.PublishedAtUtc == default ||
                               (item.Locale != ClientLanguage.Default && item.Locale != locale) ||
                               (item.Link is not null && !IsSupportedAddress(item.Link))) ||
            document.Items.Select(item => item!.Id).Distinct().Count() != document.Items.Length)
            throw new AppApiException(AppApiError.InvalidResponse);

        return [.. document.Items.OfType<NewsItem>().Select(item => item.Link is { } link &&
            link.AbsolutePath.Equals("/news.html", StringComparison.OrdinalIgnoreCase)
                ? item with { Link = WithLanguage(link, locale) } : item)];
    }

    /// <summary>Replaces the language parameter without discarding other query parameters or fragments.</summary>
    internal static Uri WithLanguage(Uri uri, string language)
    {
        var parameters = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(parameter => !Uri.UnescapeDataString(parameter.Split('=', 2)[0])
                .Equals("lang", StringComparison.OrdinalIgnoreCase));
        return new UriBuilder(uri) { Query = string.Join('&', parameters.Append($"lang={ClientLanguage.Normalize(language)}")) }.Uri;
    }

    internal sealed record OfficialNewsDocument(int Version, NewsItem?[] Items);
}
