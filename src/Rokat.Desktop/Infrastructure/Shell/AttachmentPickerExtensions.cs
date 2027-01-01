using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Infrastructure.Shell;

/// <summary>Reads local attachment paths from the file dialog.</summary>
internal static class AttachmentPickerExtensions
{
    internal static async Task<IReadOnlyList<string>> PickAttachmentPathsAsync(this TopLevel owner,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var files = await owner.OpenFilePickerFromLocalFolderAsync(new FilePickerOpenOptions
        {
            AllowMultiple = true,
            Title = Strings.Get("AttachFiles")
        }, cancellationToken, RecentFileDirectories.Chat);

        cancellationToken.ThrowIfCancellationRequested();
        RecentFileDirectories.RememberChat(files.Select(file => file.Path));
        return files.Select(file => file.Path).ToArray();
    }
}
