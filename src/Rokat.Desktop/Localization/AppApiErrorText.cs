using Rokat.Client.Core.Transport;

namespace Rokat.Desktop.Localization;

/// <summary>Shares connection failures across server checks while keeping request-specific explanations.</summary>
internal static class AppApiErrorText
{
    public static string Key(AppApiException error) => error.ServerCode switch
    {
        "ServerIdentityMismatch" or "TlsCertificateInvalid" or "SecureProtocolRequired" or
            "PublicAddressRequired" or "DnsResolutionFailed" => $"ConnectionError_{error.ServerCode}",
        _ => Key(error.Code)
    };

    public static string Key(AppApiError error) => error switch
    {
        AppApiError.Timeout or AppApiError.IncompatibleServer => $"ConnectionError_{error}",
        _ => $"Error_{error}"
    };
}
