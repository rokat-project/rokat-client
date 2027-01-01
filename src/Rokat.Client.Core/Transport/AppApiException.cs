namespace Rokat.Client.Core.Transport;

public enum AppApiError
{
    InvalidAddress,
    Unreachable,
    Timeout,
    RequestFailed,
    InvalidResponse,
    IncompatibleServer
}

/// <summary>Represents a safe client API failure without exposing server response details.</summary>
public sealed class AppApiException : Exception
{
    public AppApiException(AppApiError code, string? serverCode = null, string? requestId = null,
        int? statusCode = null, TimeSpan? retryAfter = null, string? publicExplanation = null,
        DateTimeOffset? restrictedUntil = null, long? currentVersion = null)
        : base(code.ToString())
    {
        Code = code;
        ServerCode = string.IsNullOrWhiteSpace(serverCode) ? null : serverCode;
        RequestId = string.IsNullOrWhiteSpace(requestId) ? null : requestId;
        StatusCode = statusCode;
        RetryAfter = retryAfter > TimeSpan.Zero ? retryAfter : null;
        PublicExplanation = publicExplanation is { Length: > 0 and <= 512 } &&
                            !publicExplanation.Any(character =>
                                char.IsControl(character) && character is not '\n' and not '\r' and not '\t')
            ? publicExplanation
            : null;
        RestrictedUntil = restrictedUntil;
        CurrentVersion = currentVersion;
    }

    public AppApiError Code { get; }

    /// <summary>Set locally only for a cryptographically proven peer rejected during anonymous discovery.</summary>
    public Connections.ServerTrustChange? TrustChange { get; internal init; }

    public bool IsResponseTooLarge { get; init; }

    /// <summary>Stable API code supplied by the server, when present.</summary>
    public string? ServerCode { get; }

    /// <summary>Opaque request identifier supplied by the server, when present.</summary>
    public string? RequestId { get; }

    /// <summary>HTTP status when a server response is available.</summary>
    public int? StatusCode { get; }

    /// <summary>Minimum delay supplied by the server before retrying a throttled operation.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>Server-approved explanation intended for the requesting user, never an arbitrary response body.</summary>
    public string? PublicExplanation { get; }

    public DateTimeOffset? RestrictedUntil { get; }
    public long? CurrentVersion { get; }
    public string? FieldPath { get; init; }

    public bool IsRateLimited => StatusCode == 429 ||
                                 ServerCode is ApiErrorCodes.RateLimited or ApiErrorCodes.TypingRateLimited;
}
