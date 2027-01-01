using Rokat.Client.Core.Diagnostics;
using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Diagnostics;

/// <summary>Classifies API failures consistently across HTTP, file transfers and realtime.</summary>
internal static class AppApiDiagnostics
{
    public static ClientDiagnosticError Classify(AppApiException exception) => exception.IsRateLimited
        ? ClientDiagnosticError.RateLimited
        : exception.Code switch
        {
            AppApiError.InvalidAddress => ClientDiagnosticError.InvalidAddress,
            AppApiError.Unreachable => ClientDiagnosticError.Unreachable,
            AppApiError.Timeout => ClientDiagnosticError.Timeout,
            AppApiError.InvalidResponse or AppApiError.IncompatibleServer => ClientDiagnosticError.InvalidResponse,
            AppApiError.RequestFailed => ClientDiagnosticError.RequestFailed,
            _ => ClientDiagnosticError.Unexpected
        };
}
