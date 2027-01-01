namespace Rokat.Client.Core.Transport;

public interface IAppApi
{
    Task<ServerInfoResponse> GetServerInfoAsync(Uri serverAddress, CancellationToken cancellationToken = default);

    Task<ConnectResponse> ConnectAsync(Uri serverAddress, ConnectRequest request,
        CancellationToken cancellationToken = default);

    Task LogoutAsync(Uri serverAddress, string accessToken, CancellationToken cancellationToken = default);

    Task DeleteProfileAsync(Uri serverAddress, DeleteProfileRequest request,
        CancellationToken cancellationToken = default);

    Task<PresenceHeartbeatResponse> SendPresenceHeartbeatAsync(Uri serverAddress, string accessToken,
        PresenceHeartbeatRequest request, CancellationToken cancellationToken = default);

    Task<MemberDirectoryResponse> GetMembersAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);
}
