namespace Rokat.Client.Core.Transport;

/// <summary>Searches the connected server's readable text channels.</summary>
public interface IMessageSearchApi
{
    Task<MessageSearchResponse> SearchMessagesAsync(Uri serverAddress, string accessToken, string query,
        string? cursor = null, CancellationToken cancellationToken = default);
}
