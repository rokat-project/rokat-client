using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>HTTP transport for the bounded, typed Rokat public API.</summary>
public sealed partial class HttpAppApi(
    HttpClient httpClient,
    TimeProvider? timeProvider = null,
    HttpClient? maintenanceHttpClient = null) : IAppApi, IServerTrustReceiver, IServerTrustTransitionReceiver,
    IAdministrationApi, INetworkApi, ITextChannelApi, ITextMessageApi, IMessageSearchApi,
    ITextManagementApi, IMediaSessionApi, IProfileApi, IFileApi, IPresenceApi, IMemberModerationApi
{
    void IServerTrustReceiver.Trust(Uri origin, Guid instanceId, string identityKey) =>
        ServerHttpTransport.Trust(origin, instanceId, identityKey);

    void IServerTrustTransitionReceiver.TrustHistoricalIdentity(Uri retiredOrigin, Guid instanceId, string identityKey) =>
        ServerHttpTransport.TrustHistoricalIdentity(retiredOrigin, instanceId, identityKey);

    void IServerTrustTransitionReceiver.BeginTrustChange(Rokat.Client.Core.Connections.ServerTrustChange change) =>
        ServerHttpTransport.BeginTrustChange(change);

    void IServerTrustTransitionReceiver.CompleteTrustChange(Rokat.Client.Core.Connections.ServerTrustChange change) =>
        ServerHttpTransport.CompleteTrustChange(change);

    void IServerTrustTransitionReceiver.AbortTrustChange(Rokat.Client.Core.Connections.ServerTrustChange change) =>
        ServerHttpTransport.AbortTrustChange(change);

    IServerConnectionAttempt? IServerTrustReceiver.BeginAttempt(Uri origin, Guid instanceId, string identityKey)
    {
        var handler = ServerHttpTransport.CreateAttemptHandler(origin, instanceId, identityKey);
        if (handler is null) return null;
        var client = new HttpClient(AppHttpResilience.CreateHandler(handler)) { Timeout = httpClient.Timeout };
        return new ConnectionAttempt(client, new HttpAppApi(client, timeProvider));
    }

    /// <summary>Keeps connections to a proposed address out of all shared authenticated pools.</summary>
    private sealed class ConnectionAttempt(HttpClient client, HttpAppApi api) : IServerConnectionAttempt
    {
        public IAppApi App => api;
        public INetworkApi Network => api;
        public void Dispose() => client.Dispose();
    }

    private const int MaximumResponseBytes = 64 * 1024;

    // Bootstrap includes all visible channels, settings and cursors, even when SignalR
    // subscriptions are split into several batches. Keep the same ceiling as history reads.
    private const int MaximumBootstrapResponseBytes = 8 * 1024 * 1024;

    // The web JSON encoder can escape non-ASCII characters, so the maximum page needs headroom.
    private const int MaximumTextHistoryResponseBytes = 8 * 1024 * 1024;
    private const int MaximumTextEventReplayResponseBytes = 8 * 1024 * 1024;

    public async Task<ServerInfoResponse> GetServerInfoAsync(Uri serverAddress,
        CancellationToken cancellationToken = default)
    {
        ServerInfoResponse info;
        try
        {
            info = await InvokeGeneratedAsync(serverAddress, null,
                (client, token) => client.GetApiV1ServerInfoAsync(token), cancellationToken).ConfigureAwait(false);
        }
        catch (AppApiException error) when (error.StatusCode is 404 or 405 or 426)
        {
            throw new AppApiException(AppApiError.IncompatibleServer, statusCode: error.StatusCode);
        }
        if (info.InstanceId == Guid.Empty || (!info.SetupRequired && string.IsNullOrWhiteSpace(info.Name)) ||
            info.Capabilities is null ||
            info.Capabilities.Any(string.IsNullOrWhiteSpace))
            throw new AppApiException(AppApiError.InvalidResponse);

        return info.ProtocolVersion != ProtocolConstants.ApiVersion
            ? throw new AppApiException(AppApiError.IncompatibleServer)
            : info;
    }

    public Task<ConnectResponse> ConnectAsync(Uri serverAddress, ConnectRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateAddress(serverAddress);
        var authority = ServerHttpTransport.CaptureAuthority(serverAddress, request.InstanceId);
        request = request with { CancellationId = Guid.NewGuid() };
        return RequestSessionAsync(serverAddress, request.CancellationId, authority,
            (client, token) => client.PostApiV1AuthConnectAsync(request, token), ValidateConnectResponse,
            cancellationToken);
    }

    private async Task<TResponse> RequestSessionAsync<TResponse>(Uri serverAddress, Guid cancellationId,
        ServerRequestAuthority? authority,
        Func<Generated.GeneratedAppApiClient, CancellationToken, Task<TResponse>> operation,
        Action<TResponse> validate, CancellationToken cancellationToken)
    {
        try
        {
            var response = await InvokeGeneratedAsync(serverAddress, null, operation, cancellationToken,
                    authority: authority)
                .ConfigureAwait(false);
            validate(response);
            cancellationToken.ThrowIfCancellationRequested();
            return response;
        }
        catch (AppApiException exception) when (exception.StatusCode is 405 or 426 ||
                                                 exception is { StatusCode: 404, ServerCode: null })
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new AppApiException(AppApiError.IncompatibleServer, statusCode: exception.StatusCode);
        }
        catch (AppApiException exception) when (exception.IsRateLimited)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
        catch
        {
            await CancelConnectionAttemptAsync(serverAddress, cancellationId, authority).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw;
        }
    }

    private async Task CancelConnectionAttemptAsync(Uri address, Guid cancellationId,
        ServerRequestAuthority? authority)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await InvokeGeneratedAsync(address, null,
                    (client, token) => client.PostApiV1AuthCancelAsync(
                        new CancelConnectionRequest(Guid.NewGuid(), cancellationId), token), cleanup.Token,
                    authority: authority)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Cancellation is best-effort and must not hide the original connection failure.
        }
    }

    public async Task LogoutAsync(Uri serverAddress, string accessToken, CancellationToken cancellationToken = default)
    {
        await InvokeAuthenticatedAsync(serverAddress, accessToken,
                (client, token) => client.PostApiV1AuthLogoutAsync(new LogoutRequest(Guid.NewGuid()), token),
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task DeleteProfileAsync(Uri serverAddress, DeleteProfileRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateAddress(serverAddress);
        var authority = ServerHttpTransport.CaptureAuthority(serverAddress, request.InstanceId);
        await InvokeGeneratedAsync(serverAddress, null,
                (client, token) => client.PostApiV1ProfileDeleteAsync(request, token), cancellationToken,
                authority: authority)
            .ConfigureAwait(false);
    }

    public async Task<PresenceHeartbeatResponse> SendPresenceHeartbeatAsync(Uri serverAddress, string accessToken,
        PresenceHeartbeatRequest request, CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        ArgumentNullException.ThrowIfNull(request);
        var response = await InvokeGeneratedAsync(serverAddress, accessToken,
                (client, token) => client.PostApiV1PresenceHeartbeatAsync(request, token), cancellationToken)
            .ConfigureAwait(false);
        ValidatePresenceResponse(response);
        return response;
    }

    public async Task<PresenceHeartbeatResponse> SetPresenceAsync(Uri serverAddress, string accessToken,
        UpdatePresenceRequest request, CancellationToken cancellationToken = default)
    {
        var response = await InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, token) => client.PutApiV1PresenceAsync(request, token), cancellationToken).ConfigureAwait(false);
        ValidatePresenceResponse(response);
        return response;
    }

    private static void ValidatePresenceResponse(PresenceHeartbeatResponse response)
    {
        if (response.LastSeenAt <= DateTimeOffset.UnixEpoch || !Enum.IsDefined(response.Presence) ||
            !Enum.IsDefined(response.SelectedPresence) || response.SelectedPresence == PresenceStatus.Offline ||
            response.AwayTimeoutMinutes <= 0)
            throw new AppApiException(AppApiError.InvalidResponse);
    }

    public async Task<MemberDirectoryResponse> GetMembersAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default)
    {
        var response = await InvokeAuthenticatedAsync(serverAddress, accessToken,
                (client, token) => client.GetApiV1MembersAsync(token), cancellationToken, 8 * 1024 * 1024)
            .ConfigureAwait(false);
        if (response.Groups is null || response.Version < 1) throw new AppApiException(AppApiError.InvalidResponse);
        return response;
    }

    public async Task<ConnectionLinkResponse> GetConnectionLinkAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default)
    {
        var response = await InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, token) => client.GetApiV1AdminConnectionLinkAsync(token), cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(response.Link) || response.Link.Length > 4096)
            throw new AppApiException(AppApiError.InvalidResponse);
        return response;
    }

    public async Task ChangeServerPasswordAsync(Uri serverAddress, string accessToken,
        ServerPasswordChangeRequest request, CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        ArgumentNullException.ThrowIfNull(request);

        await InvokeGeneratedAsync(serverAddress, accessToken,
                (client, token) => client.PutApiV1AdminServerPasswordAsync(request, token), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<BootstrapResponse> GetBootstrapAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default)
    {
        var response = await InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, token) => client.GetApiV1BootstrapAsync(token), cancellationToken,
            MaximumBootstrapResponseBytes, maximumErrorResponseBytes: 1024 * 1024).ConfigureAwait(false);
        ValidateBootstrapResponse(response);
        return response;
    }

    public async Task<HistoryResponse> GetHistoryAsync(Uri serverAddress, string accessToken, Guid channelId,
        long? before = null, int? limit = null, CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        if (channelId == Guid.Empty) throw new ArgumentException("Channel identifier is required.", nameof(channelId));
        if (before is <= 0) throw new ArgumentOutOfRangeException(nameof(before));
        if (limit is <= 0 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));

        var response = await InvokeGeneratedAsync(serverAddress, accessToken,
                (client, token) => client.GetApiV1ChannelsChannelIdGuidMessagesAsync(channelId, before,
                    limit: limit, cancellationToken: token), cancellationToken, MaximumTextHistoryResponseBytes)
            .ConfigureAwait(false);
        TextResponseValidator.ValidateHistoryResponse(response, channelId);
        return response;
    }

    public async Task<HistoryResponse> GetNewerHistoryAsync(Uri serverAddress, string accessToken, Guid channelId,
        long after, int? limit = null, CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        if (channelId == Guid.Empty) throw new ArgumentException("Channel identifier is required.", nameof(channelId));
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        if (limit is <= 0 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));

        var response = await InvokeGeneratedAsync(serverAddress, accessToken,
                (client, token) => client.GetApiV1ChannelsChannelIdGuidMessagesAsync(channelId, after: after,
                    limit: limit, cancellationToken: token), cancellationToken, MaximumTextHistoryResponseBytes)
            .ConfigureAwait(false);
        TextResponseValidator.ValidateHistoryResponse(response, channelId, after);
        return response;
    }

    public async Task<EventReplayResponse> GetEventsAsync(Uri serverAddress, string accessToken, Guid channelId,
        long after = 0, int? limit = null, CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        if (channelId == Guid.Empty) throw new ArgumentException("Channel identifier is required.", nameof(channelId));
        ArgumentOutOfRangeException.ThrowIfNegative(after);
        if (limit is <= 0 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));

        var response = await InvokeGeneratedAsync(serverAddress, accessToken,
            (client, token) => client.GetApiV1ChannelsChannelIdGuidEventsAsync(channelId, after, limit, token),
            cancellationToken, MaximumTextEventReplayResponseBytes).ConfigureAwait(false);
        TextResponseValidator.ValidateEventReplayResponse(response, channelId, after);
        return response;
    }

    public async Task<SendMessageResult> SendMessageAsync(Uri serverAddress, string accessToken,
        SendMessageRequest request, CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        ArgumentNullException.ThrowIfNull(request);
        ValidateSendRequest(request);

        var response = await InvokeGeneratedAsync(serverAddress, accessToken,
            (client, token) => client.PostApiV1ChannelsChannelIdGuidMessagesAsync(request.ChannelId, request, token),
            cancellationToken).ConfigureAwait(false);
        TextResponseValidator.ValidateSendResult(response, request);
        return response;
    }

    private async Task<ReadOnlyMemory<byte>> ExecuteRequestAsync(HttpRequestMessage request, HttpClient transport,
        CancellationToken requestCancellationToken, CancellationToken cancellationToken,
        int maximumResponseBytes = MaximumResponseBytes, bool fileOperation = false, Uri? clockAddress = null)
    {
        try
        {
            var requestStarted = clockAddress is not null ? _clock.GetTimestamp() : 0;
            using var response = await transport
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestCancellationToken)
                .ConfigureAwait(false);
            var body = await ReadBoundedAsync(response, maximumResponseBytes, requestCancellationToken)
                .ConfigureAwait(false);
            if (clockAddress is not null) ObserveServerClock(clockAddress, response.Headers.Date, requestStarted);
            return !response.IsSuccessStatusCode ? throw CreateResponseError(response, body, fileOperation) : body;
        }
        catch (HttpRequestException)
        {
            throw new AppApiException(AppApiError.Unreachable);
        }
        catch (IOException)
        {
            throw new AppApiException(AppApiError.Unreachable);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AppApiException(AppApiError.Timeout);
        }
    }

    private static AppApiException CreateResponseError(HttpResponseMessage response, ReadOnlyMemory<byte> body,
        bool fileOperation)
    {
        var problem = ParseProblem(body);
        var fallback = response.StatusCode switch
        {
            System.Net.HttpStatusCode.RequestEntityTooLarge when fileOperation => ApiErrorCodes.FileTooLarge,
            System.Net.HttpStatusCode.Forbidden => ApiErrorCodes.Forbidden,
            System.Net.HttpStatusCode.TooManyRequests => ApiErrorCodes.RateLimited,
            _ => null
        };
        return new AppApiException(AppApiError.RequestFailed, problem?.Code ?? fallback, problem?.RequestId,
            (int)response.StatusCode,
            HttpRetryAfter.Read(response), problem?.PublicExplanation, problem?.RestrictedUntil,
            problem?.CurrentVersion)
        { FieldPath = problem?.FieldPath };
    }

    internal static async Task<ReadOnlyMemory<byte>> ReadBoundedAsync(HttpResponseMessage response,
        int maximumResponseBytes,
        CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > maximumResponseBytes)
            throw new AppApiException(AppApiError.InvalidResponse) { IsResponseTooLarge = true };

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var capacity = (int)(response.Content.Headers.ContentLength ?? 0);
        using var buffer = new MemoryStream(capacity);
        var chunk = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            int bytesRead;
            while ((bytesRead =
                       await stream.ReadAsync(chunk.AsMemory(0, 4096), cancellationToken).ConfigureAwait(false)) > 0)
            {
                var required = buffer.Length + bytesRead;
                if (required > maximumResponseBytes)
                    throw new AppApiException(AppApiError.InvalidResponse) { IsResponseTooLarge = true };
                // Uneven reads can otherwise double the backing array past the response limit.
                if (required > buffer.Capacity)
                {
                    var capacityNeeded = Math.Max(required, Math.Max(256L, 2L * buffer.Capacity));
                    buffer.Capacity = (int)Math.Min(capacityNeeded, maximumResponseBytes);
                }

                buffer.Write(chunk, 0, bytesRead);
            }

            // This non-pooled array remains owned by the returned memory after the stream is disposed.
            return buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private static T Deserialize<T>(ReadOnlyMemory<byte> body)
    {
        try
        {
            return GeneratedApiJson.Deserialize<T>(body.Span)
                   ?? throw new AppApiException(AppApiError.InvalidResponse);
        }
        catch (JsonException)
        {
            throw new AppApiException(AppApiError.InvalidResponse);
        }
    }

    private static void ValidateConnectResponse(ConnectResponse response)
    {
        if (response.UserId == Guid.Empty || string.IsNullOrWhiteSpace(response.DisplayName) ||
            response.DisplayName.Length > 128 || response.ProfileSecret is { Length: > 4096 } ||
            response.Session is null || response.Session.UserId != response.UserId)
            throw new AppApiException(AppApiError.InvalidResponse);

        ValidateSession(response.Session);
    }

    private static void ValidateSession(SessionTokenResponse session)
    {
        if (string.IsNullOrWhiteSpace(session.SessionToken) || session.SessionToken.Length > 4096 ||
            ServerHttpTransport.IsLocalSessionCapability(session.SessionToken) ||
            session.ExpiresAt <= DateTimeOffset.UnixEpoch || session.PasswordVersion < 1 ||
            session.UserId == Guid.Empty || session.SessionId == Guid.Empty)
            throw new AppApiException(AppApiError.InvalidResponse);
    }

    private static void ValidateAccessToken(string accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken) || accessToken.Length > 4096)
            throw new ArgumentException("Access token is required.", nameof(accessToken));
    }

    private static void ValidateBootstrapResponse(BootstrapResponse response)
    {
        if (response.InstanceId == Guid.Empty || response.UserId == Guid.Empty || response.Channels is null ||
            response.ScopeWatermarks is null || response.AutoModSettings is not { Version: >= 1 })
            throw new AppApiException(AppApiError.InvalidResponse);

        var ids = new HashSet<Guid>();
        if (response.Channels.Any(channel => channel is null || channel.Id == Guid.Empty || !ids.Add(channel.Id) ||
                string.IsNullOrWhiteSpace(channel.Name) || channel.Name.Length > 128 ||
                !Enum.IsDefined(channel.Type) || channel.Position < 0 || channel.Version < 0 ||
                channel.MaxParticipants is <= 0 ||
                (channel.Type != ChannelType.Voice && channel.MaxParticipants is not null)) ||
            response.ScopeWatermarks.Any(watermark =>
                watermark.Key == Guid.Empty || watermark.Value < 0 || !ids.Contains(watermark.Key)))
            throw new AppApiException(AppApiError.InvalidResponse);
    }


    private static void ValidateSendRequest(SendMessageRequest request)
    {
        if (request.RequestId == Guid.Empty || request.ChannelId == Guid.Empty ||
            request.ClientMessageId == Guid.Empty ||
            (string.IsNullOrWhiteSpace(request.Content) &&
             (request.AttachmentIds is null || request.AttachmentIds.Count == 0)) || request.Content?.Length > 4000 ||
            request.AttachmentIds is { Count: > 10 } || request.AttachmentIds?.Any(id => id == Guid.Empty) == true)
            throw new ArgumentException("The message request is invalid.", nameof(request));
    }


    private static ProblemEnvelope? ParseProblem(ReadOnlyMemory<byte> body)
    {
        if (body.Length == 0) return null;
        try
        {
            return GeneratedApiJson.Deserialize<ProblemEnvelope>(body.Span);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void ValidateAddress(Uri address)
    {
        if (!ClientApplicationAddressPolicy.IsValidHttpOrigin(address))
            throw new AppApiException(AppApiError.InvalidAddress);
    }

    internal sealed record ProblemEnvelope(
        [property: JsonPropertyName("code")] string? Code,
        [property: JsonPropertyName("requestId")]
        string? RequestId,
        [property: JsonPropertyName("publicExplanation")]
        string? PublicExplanation = null,
        [property: JsonPropertyName("restrictedUntil")]
        DateTimeOffset? RestrictedUntil = null,
        [property: JsonPropertyName("currentVersion")]
        long? CurrentVersion = null,
        [property: JsonPropertyName("fieldPath")]
        string? FieldPath = null);
}
