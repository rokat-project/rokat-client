using Rokat.Client.Core.Text;
using Rokat.Desktop.Infrastructure.Storage;

namespace Rokat.Desktop.Services.Preferences;

/// <summary>Shares personal recent emoji between composer and reaction pickers in the active local profile.</summary>
internal static class EmojiPickerPreferences
{
    private static readonly Lock Gate = new();
    private static string? _path;
    private static EmojiRecentStore? _store;

    public static EmojiRecentStore ForCurrentProfile()
    {
        var path = DesktopDataDirectory.File("emoji-recent.json");
        lock (Gate)
        {
            if (_store is not null && string.Equals(path, _path, StringComparison.OrdinalIgnoreCase)) return _store;

            _path = path;
            _store = new EmojiRecentStore(path, DesktopProfileFiles.Adapter);

            return _store;
        }
    }
}
