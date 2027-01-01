using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Infrastructure.Shell;

/// <summary>Passes the confirmed local destination to the diagnostic archive writer.</summary>
internal static class DiagnosticArchivePickerExtensions
{
    internal static async Task<bool?> PickDiagnosticArchiveAsync(this TopLevel owner, string title, string fileName,
        Func<PickedLocalFile, CancellationToken, Task<bool>> saveArchive, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var destination = await owner.SaveFilePickerFromLocalFolderAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = fileName,
            DefaultExtension = "zip",
            ShowOverwritePrompt = true,
            FileTypeChoices =
            [new FilePickerFileType(Strings.Get("DiagnosticExportFileType")) { Patterns = ["*.zip"], MimeTypes = ["application/zip"] }]
        }, cancellationToken);
        if (destination is null) return null;

        cancellationToken.ThrowIfCancellationRequested();
        var path = destination.Path;
        if (string.IsNullOrWhiteSpace(path)) throw new IOException("A local archive destination is required.");
        return await saveArchive(destination, cancellationToken);
    }
}
