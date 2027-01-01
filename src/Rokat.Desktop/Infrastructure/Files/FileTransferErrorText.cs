using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.Infrastructure.Files;

/// <summary>Gives file transfers a consistent safe explanation of server size, quota and access rejections.</summary>
public static class FileTransferErrorText
{
    public static TextValue? Describe(Exception? exception)
    {
        return exception switch
        {
            FileSourceChangedException => TextValue.Resource("UiTheSelectedFileChangedChooseItAgain"),
            ArgumentOutOfRangeException { ParamName: "size" } =>
                TextValue.Resource("UiTheFileExceedsTheMaximumUploadSizeChooseA"),
            AppApiException error => error.ServerCode switch
            {
                ApiErrorCodes.MemberTimedOut or ApiErrorCodes.AutoModBlocked or ApiErrorCodes.AutoModUnavailable =>
                    ModerationFeedback.ForException(error, "UiActionFailed"),
                ApiErrorCodes.FileTooLarge => TextValue.Resource("UiFileTooLarge"),
                ApiErrorCodes.FileQuotaExceeded => TextValue.Resource("UiTheServerFileStorageQuotaIsExhausted"),
                ApiErrorCodes.StorageDiskLow => TextValue.Resource("AdminStorageDiskLow"),
                ApiErrorCodes.FileSumExceeded => TextValue.Resource("UiTheTotalAttachmentSizeExceedsTheMessageLimit"),
                ApiErrorCodes.FileCountExceeded => TextValue.Resource("UiTheMessageHasTooManyAttachments"),
                ApiErrorCodes.Forbidden => TextValue.Resource("UiPermissionDeniedForThisFileOperation"),
                ApiErrorCodes.FileUploadExpired => TextValue.Resource("UiTheUploadExpiredRetrySending"),
                _ => null
            },
            _ => null
        };
    }
}
