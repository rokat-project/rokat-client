using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Rokat.Desktop.Views.FileDialogs;

namespace Rokat.Desktop.Infrastructure.Shell;

/// <summary>Connects the Rokat file dialog to desktop file operations.</summary>
internal static class StoragePickerExtensions
{
    extension(TopLevel owner)
    {
        internal async Task<PickedLocalFile[]> OpenFilePickerFromLocalFolderAsync(FilePickerOpenOptions options,
            CancellationToken token = default, string? initialDirectory = null) =>
            (await PickAsync(owner, options, token, initialDirectory)).Select(path => new PickedLocalFile(path)).ToArray();

        internal async Task<PickedLocalFile?> SaveFilePickerFromLocalFolderAsync(FilePickerSaveOptions options,
            CancellationToken token = default)
        {
            if (owner is not Window window) throw new InvalidOperationException("A desktop window is required for file selection.");
            var selection = await ManagedFileDialog.ShowSaveAsync(window, options, token);
            return selection is { } selected ? new PickedLocalFile(selected.Path, selected.OverwriteConfirmed) : null;
        }

        internal Task<string[]> OpenFolderPickerFromLocalFolderAsync(FolderPickerOpenOptions options,
            CancellationToken token = default) => PickAsync(owner, options, token);
    }

    private static Task<string[]> PickAsync(TopLevel owner, PickerOptions options, CancellationToken token,
        string? initialDirectory = null) =>
        owner is Window window
            ? ManagedFileDialog.ShowAsync(window, options, token, initialDirectory)
            : throw new InvalidOperationException("A desktop window is required for file selection.");
}

/// <summary>A selected local path. Files are opened only when the caller accepts the selection.</summary>
public sealed class PickedLocalFile(string path, bool overwriteConfirmed = false)
{
    public string Path => path;
    public bool OverwriteConfirmed => overwriteConfirmed;
    internal Task<Stream> OpenReadAsync() => Task.Run<Stream>(() => File.OpenRead(path));
    internal Task<Stream> OpenWriteAsync() => Task.Run<Stream>(() => new FileStream(path,
        overwriteConfirmed ? FileMode.Create : FileMode.CreateNew, FileAccess.Write, FileShare.None));
}
