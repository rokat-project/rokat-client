using System.Text;
using System.Text.Json;
using Rokat.Client.Core.Transport;
using Rokat.Client.Core.Connections;

namespace Rokat.Client.Transport.Network;

/// <summary>Reads and reports public server listings using only the official HTTPS catalog origin.</summary>
public sealed class OfficialCatalogClient : IDisposable
{
    private static readonly Uri Origin = new("https://rokat.net/");
    private const int MaximumPageBytes = 1024 * 1024;
    private const int MaximumIconBytes = 256 * 1024;
    private readonly HttpClient _client;

    public OfficialCatalogClient() : this(ServerHttpTransport.CreatePublicHandler()) { }

    internal OfficialCatalogClient(HttpMessageHandler handler) =>
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Reads one bounded search page. Search terms are sent in the JSON body, never in the URL.</summary>
    public async Task<ServerCatalogPage> ReadServersAsync(ServerCatalogQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Limit is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(query));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(Origin, "api/catalog/servers/search"));
        request.Content = new StringContent(JsonSerializer.Serialize(query, NetworkTransportJsonContext.Default.ServerCatalogQuery),
            Encoding.UTF8, "application/json");
        using var timeout = CreateTimeout(cancellationToken);
        using var response = await SendAsync(request, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var bytes = await ReadBoundedAsync(response, MaximumPageBytes, timeout.Token).ConfigureAwait(false);
        var page = JsonSerializer.Deserialize(bytes, NetworkTransportJsonContext.Default.ServerCatalogPage);
        if (page?.Items is not { } items || items.Length > query.Limit ||
            page.Total < items.Length || page.CatalogTotal < page.Total ||
            !AreListingsValid(items) || items.DistinctBy(card => card.Id).Count() != items.Length ||
            (page.NextCursor is { } next && (items.Length != query.Limit || string.IsNullOrWhiteSpace(next) ||
                next.Length > 96 || next == query.Cursor)) ||
            (query.Cursor is null ? !ValidFilters(page.Filters) : page.Filters is not null))
            throw new InvalidDataException("The official catalog returned an invalid server page.");
        return page;
    }

    private static bool ValidFilters(ServerCatalogFilters? filters) =>
        filters is { Categories.Length: <= 15, Tags.Length: <= 100, Languages: not null } &&
        filters.Categories.All(value => !string.IsNullOrWhiteSpace(value)) &&
        filters.Categories.Distinct().Count() == filters.Categories.Length &&
        filters.Tags.All(item => item is { Count: >= 0, Tag.Length: >= 2 and <= 24 } &&
            item.Tag.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) &&
        filters.Tags.DistinctBy(item => item.Tag).Count() == filters.Tags.Length &&
        filters.Languages.All(value => value is { Length: 2 or 3 } && value.All(char.IsAsciiLetterLower)) &&
        filters.Languages.Distinct().Count() == filters.Languages.Length;

    internal static bool AreListingsValid(IEnumerable<PublicListing?> listings) => listings.All(item =>
        item is { Id: > 0, Revision: > 0 } &&
        !string.IsNullOrWhiteSpace(item.Name) && item.Name.EnumerateRunes().Count() <= 100 &&
        !string.IsNullOrWhiteSpace(item.Description) && item.Description.EnumerateRunes().Count() <= 200 &&
        item is
        {
            Categories.Length: >= 1 and <= 3, Tags.Length: <= 5, Languages.Length: >= 1 and <= 10,
            MemberCount: not < 0, OnlineCount: not < 0
        } &&
        !(item is { MemberCount: { } members, OnlineCount: { } online } && online > members) &&
        TryServerAction(item.ActionUrl, out _) &&
        (item.IconUrl is null || IsOfficialIcon(item.Id, item.IconUrl)));

    /// <summary>Loads one same-origin, bounded raster icon.</summary>
    public async Task<byte[]?> ReadIconAsync(PublicListing listing, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(listing);
        if (listing.IconUrl is null || !IsOfficialIcon(listing.Id, listing.IconUrl)) return null;
        using var timeout = CreateTimeout(cancellationToken);
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get,
            new Uri(Origin, listing.IconUrl)), timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is not ("image/png" or "image/jpeg" or "image/webp") ||
            response.Content.Headers.ContentLength is > MaximumIconBytes) return null;
        return await ReadBoundedAsync(response, MaximumIconBytes, timeout.Token).ConfigureAwait(false);
    }

    /// <summary>Sends a public report for the exact revision the visitor reviewed.</summary>
    public async Task ReportAsync(PublicListing listing, ListingReport report,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(listing);
        ArgumentNullException.ThrowIfNull(report);
        if (listing.Id <= 0 || report.RequestId == Guid.Empty || report.ExpectedRevision != listing.Revision ||
            report.Reason is not ("spam" or "fraud" or "malware" or "prohibited" or "offensive" or "misleading" or
                "incorrect" or "unavailable" or "other") || report.Comment?.Length > 1000)
            throw new ArgumentException("The report is invalid.", nameof(report));
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(Origin, $"api/catalog/servers/{listing.Id}/reports"));
        request.Content = new StringContent(JsonSerializer.Serialize(report, NetworkTransportJsonContext.Default.ListingReport),
            Encoding.UTF8, "application/json");
        using var timeout = CreateTimeout(cancellationToken);
        using var response = await SendAsync(request, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>Parses and validates the server connection link from a catalog card.</summary>
    public static bool TryServerAction(string actionUrl, out Uri serverAddress)
    {
        serverAddress = null!;
        try
        {
            var link = new ConnectionLinkParser().Parse(actionUrl);
            if (!ServerAddressPolicy.IsValidHttpOrigin(link.ServerAddress)) return false;
            serverAddress = link.ServerAddress;
            return true;
        }
        catch (ConnectionLinkParseException) { return false; }
    }

    private static bool IsOfficialIcon(long id, string url) => Uri.TryCreate(Origin, url, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.Host.Equals(Origin.Host, StringComparison.OrdinalIgnoreCase) &&
        uri.Port == Origin.Port && uri.AbsolutePath.StartsWith($"/api/catalog/servers/{id}/icon/", StringComparison.Ordinal) &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0;

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using (request)
        {
            return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static CancellationTokenSource CreateTimeout(CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        return timeout;
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, int maximum, CancellationToken token)
    {
        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength is > 0 && contentLength > maximum)
            throw new InvalidDataException("The catalog response exceeded its size limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0) return output.ToArray();
            if (output.Length + read > maximum) throw new InvalidDataException("The catalog response exceeded its size limit.");
            output.Write(buffer, 0, read);
        }
    }

    /// <inheritdoc />
    public void Dispose() => _client.Dispose();
}
