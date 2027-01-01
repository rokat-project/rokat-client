using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace Rokat.Desktop.Infrastructure.Shell;

/// <summary>Selects a single local file.</summary>
internal static class FilePickerExtensions
{
    internal static async Task<PickedLocalFile?> OpenSingleFileAsync(this TopLevel owner,
        string? title, CancellationToken cancellationToken, IReadOnlyList<FilePickerFileType>? fileTypes = null)
    {
        var files = await owner.OpenFilePickerFromLocalFolderAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = fileTypes
        }, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        return files.FirstOrDefault();
    }
}
