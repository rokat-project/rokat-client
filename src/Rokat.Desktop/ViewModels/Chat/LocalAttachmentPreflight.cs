using Rokat.Client.Core.Files;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Checks the selected local sources before a message enters the outgoing queue.</summary>
internal static class LocalAttachmentPreflight
{
    public static IReadOnlyList<TextValue> Validate(IEnumerable<FileAttachmentDraft> files)
    {
        var errors = new List<TextValue>();
        foreach (var file in files)
        {
            try
            {
                var source = new FileInfo(file.SourcePath);
                if (!source.Exists)
                    errors.Add(TextValue.Resource("ChatAttachmentSourceUnavailable", file.FileName));
                else if (source.Length != file.Size || source.LastWriteTimeUtc != file.SourceModifiedUtc)
                    errors.Add(TextValue.Resource("ChatAttachmentSourceChanged", file.FileName));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                          ArgumentException or NotSupportedException)
            {
                errors.Add(TextValue.Resource("ChatAttachmentSourceUnavailable", file.FileName));
            }
        }
        return errors;
    }
}
