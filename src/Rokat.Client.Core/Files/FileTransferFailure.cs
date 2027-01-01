using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Files;

/// <summary>Distinguishes server policy rejections from transfer failures that can be retried.</summary>
public static class FileTransferFailure
{
    public static bool IsRetryable(Exception? failure)
    {
        return failure is not AppApiException
        {
            ServerCode: ApiErrorCodes.FileTooLarge or ApiErrorCodes.FileQuotaExceeded or ApiErrorCodes.FileSumExceeded
            or
            ApiErrorCodes.FileCountExceeded or ApiErrorCodes.Forbidden or ApiErrorCodes.Banned or
            ApiErrorCodes.SessionRevoked or ApiErrorCodes.SessionExpired or ApiErrorCodes.FileUploadExpired or
            ApiErrorCodes.FileNotFound or ApiErrorCodes.FileSourceUnavailable or ApiErrorCodes.InvalidRequest
        } && failure is not (InvalidDataException or FileSourceChangedException or UnauthorizedAccessException
            or ArgumentException);
    }
}
