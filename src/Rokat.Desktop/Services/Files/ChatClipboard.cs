using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;

namespace Rokat.Desktop.Services.Files;

/// <summary>Reads local files or a screenshot from the clipboard for a chat composer.</summary>
internal static class ChatClipboard
{
    public static async Task<ChatClipboardContent?> ReadAsync(IClipboard clipboard, Func<bool> isCurrent)
    {
        using var data = await clipboard.TryGetDataAsync();
        if (data is null || !isCurrent()) return null;

        // A file copy can also advertise a thumbnail. Keep the original file.
        var items = await data.TryGetFilesAsync();
        if (!isCurrent()) return null;
        var paths = LocalFiles(items);
        if (paths.Length > 0) return new ChatClipboardContent(paths);

        using var bitmap = await data.TryGetBitmapAsync();
        if (!isCurrent()) return null;
        if (bitmap is null)
        {
            var text = await data.TryGetTextAsync();
            return isCurrent() ? new ChatClipboardContent([], Text: text) : null;
        }

        var image = await ClipboardImageFile.CreateAsync(bitmap);
        if (isCurrent()) return new ChatClipboardContent([image.SourcePath], image);
        image.Dispose();
        return null;
    }

    internal static string[] LocalFiles(IEnumerable<IStorageItem>? items) =>
        items?.OfType<IStorageFile>()
            .Select(file => file.TryGetLocalPath() ?? throw new InvalidDataException("A local source is required."))
            .ToArray() ?? [];
}

/// <summary>Contains clipboard paths and owns a temporary image until the caller retains or disposes it.</summary>
internal sealed record ChatClipboardContent(IReadOnlyList<string> Paths, ClipboardImageFile? Image = null,
    string? Text = null)
{
    internal void PasteText(TextBox editor)
    {
        // Use the same clipboard snapshot. Re-reading it asynchronously could paste into a different conversation.
        if (!string.IsNullOrEmpty(Text))
            editor.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = Text });
    }
}
