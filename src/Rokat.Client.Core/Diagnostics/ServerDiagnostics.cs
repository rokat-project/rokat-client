using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Diagnostics;

/// <summary>
/// Reads advertised server capabilities, defaulting addresses without a scheme to HTTP.
/// </summary>
public sealed class ServerDiagnostics(IAppApi appApi)
{
    public async Task<ServerInfoResponse> CheckAsync(string address, CancellationToken cancellationToken = default)
    {
        var candidate = address.Trim();
        if (!candidate.Contains("://", StringComparison.Ordinal)) candidate = $"http://{candidate}";
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var serverAddress) ||
            serverAddress.Scheme is not ("http" or "https"))
            throw new AppApiException(AppApiError.InvalidAddress);

        var response = await appApi.GetServerInfoAsync(serverAddress, cancellationToken);
        return response;
    }
}
