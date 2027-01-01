using Rokat.Client.Core.Files;

namespace Rokat.Client.Core.Text;

/// <summary>Applies local message and attachment limits independently of the composer controls.</summary>
public static class TextCompositionPolicy
{
    public const int MaximumContentLength = 4000;

    public static bool CanSubmit(string? content, IEnumerable<FileAttachmentDraft> attachments)
    {
        var selection = attachments.ToArray();
        return (content?.Length ?? 0) <= MaximumContentLength &&
               (!string.IsNullOrWhiteSpace(content) || selection.Length > 0) &&
               selection.Length <= FileUploadPolicyDto.MaximumAttachmentsPerMessage &&
               selection.All(file => file.Size > 0) &&
               TotalFits(selection, FileUploadPolicyDto.MaximumMessageAttachmentsBytes);
    }

    public static bool CanAddAttachment(IEnumerable<FileAttachmentDraft> attachments,
        FileAttachmentDraft candidate, FileTransferLimits? limits)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var selection = attachments.ToArray();
        return limits is not null && candidate.DraftId != Guid.Empty && candidate.Size > 0 &&
               candidate.Size <= limits.MaxFileSizeBytes && selection.Length < limits.MaxAttachmentsPerMessage &&
               !selection.Any(file => file.DraftId == candidate.DraftId || file.SourcePath == candidate.SourcePath) &&
               TotalFits(selection.Append(candidate), limits.MaxMessageAttachmentsBytes);
    }

    public static bool AttachmentsFit(IEnumerable<FileAttachmentDraft> attachments, FileTransferLimits limits)
    {
        var selection = attachments.ToArray();
        return selection.Length <= limits.MaxAttachmentsPerMessage &&
               selection.All(file => file.Size > 0 && file.Size <= limits.MaxFileSizeBytes) &&
               TotalFits(selection, limits.MaxMessageAttachmentsBytes);
    }

    private static bool TotalFits(IEnumerable<FileAttachmentDraft> files, long maximum)
    {
        long total = 0;
        foreach (var file in files)
        {
            if (file.Size < 0 || file.Size > maximum - total) return false;
            total += file.Size;
        }

        return true;
    }
}
