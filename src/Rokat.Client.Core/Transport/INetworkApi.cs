namespace Rokat.Client.Core.Transport;

/// <summary>Accesses personal encrypted snapshots and the anonymous discovery feed of a single server.</summary>
public interface INetworkApi
{
    Task<NetworkProfileStateDto> GetNetworkProfileStateAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<NetworkProfileDto> GetNetworkProfileAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<NetworkProfileStateDto> WriteNetworkProfileAsync(Uri serverAddress, string accessToken,
        NetworkWriteProfileRequest request, CancellationToken cancellationToken = default);

    Task<NetworkProfileStateDto> DeleteNetworkProfileAsync(Uri serverAddress, string accessToken,
        NetworkDeleteProfileRequest request, CancellationToken cancellationToken = default);

    Task<NetworkProfileDto> RecoverNetworkProfileAsync(Uri serverAddress,
        NetworkRecoverRequest request, CancellationToken cancellationToken = default);

    /// <summary>Recovers a snapshot only from the caller's previously verified instance.</summary>
    Task<NetworkProfileDto> RecoverNetworkProfileForInstanceAsync(Uri serverAddress, Guid instanceId,
        NetworkRecoverRequest request, CancellationToken cancellationToken = default);

    Task<NetworkContributionStateDto> GetNetworkContributionAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<NetworkContributionStateDto> WriteNetworkContributionAsync(Uri serverAddress, string accessToken,
        NetworkContributionRequest request, CancellationToken cancellationToken = default);

    Task<NetworkPageDto> GetNetworkRecommendationsAsync(Uri serverAddress, string accessToken,
        string? cursor, CancellationToken cancellationToken = default);
}
