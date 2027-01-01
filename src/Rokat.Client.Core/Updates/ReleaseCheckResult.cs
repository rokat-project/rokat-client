namespace Rokat.Client.Core.Updates;

public enum ReleaseCheckFailure
{
    None,
    Unknown,
    Network,
    Timeout,
    ServiceUnavailable,
    NoRelease,
    MissingKeys,
    VerificationFailed
}

/// <summary>Reports the verified release or a bounded failure reason, without exposing exception details to the UI.</summary>
public sealed record ReleaseCheckResult(StableRelease? Release, ReleaseCheckFailure Failure);
