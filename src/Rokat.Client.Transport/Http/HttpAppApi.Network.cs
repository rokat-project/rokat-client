using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Uses the generated JSON client with an independent limit for the base64-encoded snapshot.</summary>
public sealed partial class HttpAppApi
{
    internal const int NetworkProfileRequestLimit = 46 * 1024 * 1024;
    internal const int NetworkContributionRequestLimit = 12 * 1024 * 1024;
    private const int NetworkDownloadLimit = NetworkProfileRequestLimit;

    public Task<NetworkSettingsDto> GetNetworkSettingsAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminNetworkAsync(null, ct),
            cancellationToken, MaximumAdministrationResponseBytes, callerOwnsRetry: true, suppressFailureLogging: true);

    public Task<NetworkSettingsDto> GetNetworkQuotaSummaryAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AdminNetworkAsync(true, ct),
            cancellationToken, MaximumAdministrationResponseBytes, callerOwnsRetry: true, suppressFailureLogging: true);

    public Task<NetworkSettingsDto> UpdateNetworkSettingsAsync(Uri serverAddress, string accessToken,
        UpdateNetworkSettingsRequest request, CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PutApiV1AdminNetworkAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes, callerOwnsRetry: true, suppressFailureLogging: true);

    public Task<NetworkProfileStateDto> GetNetworkProfileStateAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1NetworkProfileStateAsync(ct),
            cancellationToken, MaximumAdministrationResponseBytes, callerOwnsRetry: true, suppressFailureLogging: true);

    public Task<NetworkProfileDto> GetNetworkProfileAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1NetworkProfileAsync(ct),
            cancellationToken, NetworkDownloadLimit, maintenance: true, callerOwnsRetry: true, suppressFailureLogging: true);

    public Task<NetworkProfileStateDto> WriteNetworkProfileAsync(Uri serverAddress, string accessToken,
        NetworkWriteProfileRequest request, CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PutApiV1NetworkProfileAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes, maintenance: true, callerOwnsRetry: true, suppressFailureLogging: true);

    public Task<NetworkProfileStateDto> DeleteNetworkProfileAsync(Uri serverAddress, string accessToken,
        NetworkDeleteProfileRequest request, CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PostApiV1NetworkProfileDeleteAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes, callerOwnsRetry: true, suppressFailureLogging: true);

    public Task<NetworkProfileDto> RecoverNetworkProfileAsync(Uri serverAddress,
        NetworkRecoverRequest request, CancellationToken cancellationToken = default) =>
        InvokeGeneratedAsync(serverAddress, null,
            (client, ct) => client.PostApiV1NetworkRecoverAsync(request, ct),
            cancellationToken, NetworkDownloadLimit, maintenance: true, callerOwnsRetry: true, suppressFailureLogging: true);

    public Task<NetworkProfileDto> RecoverNetworkProfileForInstanceAsync(Uri serverAddress, Guid instanceId,
        NetworkRecoverRequest request, CancellationToken cancellationToken = default)
    {
        ValidateAddress(serverAddress);
        var authority = ServerHttpTransport.CaptureAuthority(serverAddress, instanceId);
        return InvokeGeneratedAsync(serverAddress, null,
            (client, ct) => client.PostApiV1NetworkRecoverAsync(request, ct),
            cancellationToken, NetworkDownloadLimit, maintenance: true, callerOwnsRetry: true,
            suppressFailureLogging: true, authority: authority);
    }

    public Task<NetworkContributionStateDto> GetNetworkContributionAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1NetworkContributionAsync(ct),
            cancellationToken, MaximumAdministrationResponseBytes, callerOwnsRetry: true, suppressFailureLogging: true);

    public Task<NetworkContributionStateDto> WriteNetworkContributionAsync(Uri serverAddress, string accessToken,
        NetworkContributionRequest request, CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.PutApiV1NetworkContributionAsync(request, ct),
            cancellationToken, MaximumAdministrationResponseBytes, callerOwnsRetry: true, suppressFailureLogging: true);

    public Task<NetworkPageDto> GetNetworkRecommendationsAsync(Uri serverAddress, string accessToken,
        string? cursor, CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1NetworkRecommendationsAsync(cursor, ct),
            cancellationToken, 512 * 1024, callerOwnsRetry: true, suppressFailureLogging: true);
}
