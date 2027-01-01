using Avalonia.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Storage;
using Serilog;

namespace Rokat.Desktop.Services.Preferences;

/// <summary>Persists per-profile desktop shortcut overrides through the atomic local JSON store.</summary>
internal sealed class DesktopShortcutPreferences
{
    private static string FilePath => DesktopDataDirectory.File("desktop-shortcuts.json");

    public Dictionary<ShortcutAction, Key[]> Overrides { get; init; } = [];

    public static DesktopShortcutPreferences? Load() =>
        DesktopJsonFile.Read(FilePath, RokatDesktopJsonContext.Default.DesktopShortcutPreferences);

    public bool Save()
    {
        try
        {
            DesktopJsonFile.Write(FilePath, this, RokatDesktopJsonContext.Default.DesktopShortcutPreferences);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Logger.WriteSafeFailure(error, "SaveDesktopShortcutPreferences");
            return false;
        }
    }
}
