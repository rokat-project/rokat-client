using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Files;

/// <summary>Accepts a completed upload only when the server confirms its intent identity, size and stored source.</summary>
public static class FileUploadConfirmation
{
    internal static readonly TimeSpan MaximumWait = TimeSpan.FromMinutes(30);

    /// <summary>Allows a slow server-side copy to finish while bounding requests to a stalled upload.</summary>
    internal static TimeSpan NextPollDelay(FileUploadStatusDto status, TimeSpan elapsed, DateTimeOffset now)
    {
        if (elapsed < TimeSpan.FromSeconds(35)) return TimeSpan.FromSeconds(1);
        // A full Tus offset can precede Completing while the server recovers an interrupted PATCH.
        if (status.State is not ("Active" or "Completing") || status.ExpiresAt <= now || elapsed >= MaximumWait)
            throw new AppApiException(AppApiError.Timeout);
        return TimeSpan.FromSeconds(5);
    }

    public static void RequireCompleted(FileUploadStatusDto status, Guid uploadId, long expectedLength)
    {
        if (!IsCompleted(status, uploadId, expectedLength))
            throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.FileSourceUnavailable);
    }

    internal static bool IsCompleted(FileUploadStatusDto status, Guid uploadId, long expectedLength)
    {
        if (status.UploadId != uploadId || status.ExpectedLength != expectedLength)
            throw new AppApiException(AppApiError.InvalidResponse);
        if (status.State is "Active" or "Completing" or "Cancelled" or "Expired") return false;
        if (status.State != "Completed") throw new AppApiException(AppApiError.InvalidResponse);
        if (status.FileId is not { } fileId || fileId == Guid.Empty)
            throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.FileSourceUnavailable);
        return true;
    }
}
