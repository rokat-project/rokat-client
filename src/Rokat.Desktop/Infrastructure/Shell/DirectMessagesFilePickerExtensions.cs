using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Infrastructure.Shell;

/// <summary>Reads local file and directory paths from the file dialog for direct messages.</summary>
internal static class DirectMessagesFilePickerExtensions
{
    extension(TopLevel host)
    {
        internal async Task<string[]> PickDirectMessageOfferPathsAsync(CancellationToken cancellationToken)
        {
            var files = await host.OpenFilePickerFromLocalFolderAsync(new FilePickerOpenOptions
            {
                Title = Strings.Get("DirectMessagesOfferFiles"),
                AllowMultiple = true
            }, cancellationToken, RecentFileDirectories.Chat);
            cancellationToken.ThrowIfCancellationRequested();
            var paths = files.Select(file => file.Path).ToArray();
            RecentFileDirectories.RememberChat(paths);
            return paths;
        }

        internal async Task<string?> PickDirectMessageSaveDirectoryAsync(CancellationToken cancellationToken)
        {
            var folders = await host.OpenFolderPickerFromLocalFolderAsync(new FolderPickerOpenOptions
            {
                Title = Strings.Get("DirectMessagesSaveFolder"),
                AllowMultiple = false
            }, cancellationToken);
            var folder = folders is [var first, ..] ? first : null;
            cancellationToken.ThrowIfCancellationRequested();
            return folder;
        }
    }
}
