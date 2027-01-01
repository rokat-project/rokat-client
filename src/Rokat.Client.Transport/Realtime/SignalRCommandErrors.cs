using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Rokat.Client.Core.Transport;
using Rokat.Client.Transport.Http;

namespace Rokat.Client.Transport.Realtime;

/// <summary>Converts the safe Hub failure envelope to the same typed errors used by HTTP application commands.</summary>
public static class SignalRCommandErrors
{
    public static AppApiException ToApplicationException(HubException exception)
    {
        if (exception.Message.Length > 4096) return new AppApiException(AppApiError.RequestFailed);

        var payload = exception.Message;
        const string invocationPrefix = "An unexpected error occurred invoking '";
        const string hubSeparator = "' on the server. HubException: ";
        if (payload.StartsWith(invocationPrefix, StringComparison.Ordinal))
        {
            var separator = payload.IndexOf(hubSeparator, invocationPrefix.Length, StringComparison.Ordinal);
            if (separator < 0) return new AppApiException(AppApiError.RequestFailed);
            var method = payload.AsSpan(invocationPrefix.Length, separator - invocationPrefix.Length);
            if (method.IsEmpty || method.Length > 64 ||
                method.ToString().Any(character => !char.IsAsciiLetterOrDigit(character)))
                return new AppApiException(AppApiError.RequestFailed);
            payload = payload[(separator + hubSeparator.Length)..];
        }

        try
        {
            var failure = GeneratedApiJson.Deserialize<HubCommandFailure>(payload);
            if (failure is not null && ApiErrorCodes.IsKnown(failure.Code))
                return new AppApiException(AppApiError.RequestFailed, failure.Code,
                    Guid.TryParse(failure.RequestId, out var requestId) ? requestId.ToString("D") : null,
                    retryAfter: failure.RetryAfterSeconds is > 0
                        ? TimeSpan.FromSeconds(Math.Min(failure.RetryAfterSeconds.Value, 86_400))
                        : failure.Code == ApiErrorCodes.RateLimited
                            ? TimeSpan.FromSeconds(1)
                            : null,
                    publicExplanation: failure.PublicExplanation,
                    restrictedUntil: failure.RestrictedUntil,
                    currentVersion: failure.CurrentVersion);
        }
        catch (JsonException jsonException)
        {
            Trace.WriteLine($"SignalR failure envelope was not valid JSON: {jsonException.Message}");
        }

        return new AppApiException(AppApiError.RequestFailed);
    }
}
