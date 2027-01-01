namespace Rokat.Client.Core.Transport;

public interface IPresenceApi
{
    Task<PresenceHeartbeatResponse> SetPresenceAsync(Uri serverAddress, string accessToken,
        UpdatePresenceRequest request, CancellationToken cancellationToken = default);
}
