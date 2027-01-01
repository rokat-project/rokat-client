using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Files;

/// <summary>Keeps resumable upload credentials on the server that authorized the transfer.</summary>
public static class FileUploadEndpointPolicy
{
    public static bool IsSameOrigin(Uri serverAddress, Uri endpoint)
    {
        return serverAddress.IsAbsoluteUri && endpoint is { IsAbsoluteUri: true, UserInfo.Length: 0 } &&
               endpoint.Scheme == serverAddress.Scheme && endpoint.Host == serverAddress.Host &&
               endpoint.Port == serverAddress.Port;
    }

    public static Uri RequireSameOrigin(Uri serverAddress, Uri endpoint)
    {
        return IsSameOrigin(serverAddress, endpoint)
            ? endpoint
            : throw new AppApiException(AppApiError.InvalidResponse);
    }
}
