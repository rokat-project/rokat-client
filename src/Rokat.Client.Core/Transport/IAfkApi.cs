namespace Rokat.Client.Core.Transport;

/// <summary>Reads silent membership and permits explicit entry without issuing a media token.</summary>
public interface IAfkApi
{
    Task<AfkStateResponse> GetAfkStateAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<AfkStateResponse> EnterAfkAsync(Uri serverAddress, string accessToken, EnterAfkRequest request,
        CancellationToken cancellationToken = default);
}
