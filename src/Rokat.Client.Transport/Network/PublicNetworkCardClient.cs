using System.Text.Json;
using Rokat.Client.Core.Transport;
using Rokat.Contracts.Transport;

namespace Rokat.Client.Transport.Network;

/// <summary>The server no longer permits public discovery of this card.</summary>
public sealed class NetworkCardIneligibleException : Exception;

/// <summary>Fetches a public Network card without sending session credentials.</summary>
public interface IPublicNetworkCardClient
{
    Task<NetworkCardDto> ReadAsync(string origin, Guid expectedInstanceId, CancellationToken cancellationToken = default);
    Task<bool> IsCurrentAsync(string origin, Guid expectedInstanceId, CancellationToken cancellationToken = default);
}

/// <summary>Revalidates each Network candidate on its own public transport connection.</summary>
public sealed class PublicNetworkCardClient : IPublicNetworkCardClient, IDisposable
{
    private const int MaximumResponseBytes = 512 * 1024;
    private readonly HttpClient _client;

    /// <summary>Creates a credential-free client with DNS pinning and public-address restrictions.</summary>
    public PublicNetworkCardClient() : this(CreateHandler()) { }

    internal PublicNetworkCardClient(HttpMessageHandler handler) =>
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };

    private static HttpMessageHandler CreateHandler() =>
        ServerHttpTransport.CreatePreviewHandler(publicOnly: true);

    private async Task<HttpResponseMessage> RequestCardAsync(HttpRequestMessage request, CancellationToken token)
    {
        try
        {
            return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error.GetBaseException() is
            AppApiException { ServerCode: "ServerIdentityMismatch" } or
            RokatTransportException { Code: "ServerIdentityMismatch" })
        {
            // A previously visible candidate must disappear on a binding conflict, even if the URL is unchanged.
            throw new NetworkCardIneligibleException();
        }
    }

    /// <summary>Loads and validates the current public card for an instance.</summary>
    public async Task<NetworkCardDto> ReadAsync(string origin, Guid expectedInstanceId,
        CancellationToken cancellationToken = default)
    {
        if (expectedInstanceId == Guid.Empty || !Uri.TryCreate(origin, UriKind.Absolute, out var address) ||
            !IsPublicOriginSyntax(address) ||
            !await ServerAddressPolicy.IsSupportedHostAsync(address, cancellationToken).ConfigureAwait(false))
            throw new HttpRequestException("The candidate address is not publicly reachable.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var uri = new Uri(address.GetLeftPart(UriPartial.Authority) + "/api/v1/network/card", UriKind.Absolute);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
        using var response = await RequestCardAsync(request, timeout.Token).ConfigureAwait(false);
        var peer = RokatHttp.GetPeer(response.RequestMessage);
        if (peer is null || peer.InstanceId != expectedInstanceId)
            throw new NetworkCardIneligibleException();
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) throw new NetworkCardIneligibleException();
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "application/json")
            throw new InvalidDataException("The public card returned an unsupported content type.");
        if (response.Content.Headers.ContentLength is > MaximumResponseBytes)
            throw new InvalidDataException("The public card exceeded its size limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false);
            if (read == 0) break;
            if (buffer.Length + read > MaximumResponseBytes)
                throw new InvalidDataException("The public card exceeded its size limit.");
            buffer.Write(chunk, 0, read);
        }
        var card = JsonSerializer.Deserialize(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)),
            NetworkTransportJsonContext.Default.NetworkCardDto);
        if (card?.InstanceId == expectedInstanceId && (card.PasswordRequired || !card.Discoverable))
            throw new NetworkCardIneligibleException();
        return !IsValidCard(card, expectedInstanceId)
            ? throw new InvalidDataException("The public card failed validation.")
            : card! with { IdentityKey = peer.PublicKey };
    }

    internal static bool IsValidCard(NetworkCardDto? card, Guid expectedInstanceId) =>
        card is not null && card.InstanceId == expectedInstanceId && card is { PasswordRequired: false, Discoverable: true } &&
        !string.IsNullOrWhiteSpace(card.Name) && card.Name.EnumerateRunes().Count() <= 120 &&
        (card.Description is null || card.Description.EnumerateRunes().Count() <= 2000) &&
        card is { MemberCount: >= 0, OnlineCount: >= 0 } && card.OnlineCount <= card.MemberCount &&
        card.Icon is not { Length: > 256 * 1024 } && card.Icon is null == card.IconContentType is null &&
        card.IconContentType is null or "image/png" or "image/jpeg" or "image/webp";

    /// <summary>Validates a public HTTP(S) origin before DNS resolution.</summary>
    public static bool IsPublicOriginSyntax(Uri? address) =>
        address is { Scheme: "http" or "https" } &&
        ServerAddressPolicy.IsValidHttpOrigin(address);

    /// <summary>Revalidates the candidate immediately before opening its connection.</summary>
    public async Task<bool> IsCurrentAsync(string origin, Guid expectedInstanceId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await ReadAsync(origin, expectedInstanceId, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is NetworkCardIneligibleException or HttpRequestException or IOException or InvalidDataException or
                                          TaskCanceledException or JsonException or ArgumentException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public void Dispose() => _client.Dispose();
}
