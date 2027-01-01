using Avalonia.Controls;
using Avalonia.Input.Platform;

namespace Rokat.Desktop.Infrastructure.Shell;

/// <summary>Reads and writes plain text through the clipboard of a control's desktop host.</summary>
internal static class DesktopClipboardExtensions
{
    internal static Task<string?> TryReadClipboardTextAsync(this TopLevel host) =>
        host.Clipboard?.TryGetTextAsync() ?? Task.FromResult<string?>(null);

    internal static async Task<bool> TryWriteClipboardTextAsync(this Control owner, string text)
    {
        if (TopLevel.GetTopLevel(owner)?.Clipboard is not { } clipboard) return false;
        await clipboard.SetTextAsync(text);
        return true;
    }
}
