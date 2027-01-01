using Avalonia.Controls;
using Avalonia.Platform;

namespace Rokat.Desktop.Infrastructure.Shell;

/// <summary>Loads the shared application icon used by desktop windows and the notification-area tray.</summary>
internal static class DesktopIcon
{
    public static WindowIcon Create()
    {
        using var stream = AssetLoader.Open(new Uri("avares://Rokat.Desktop/Assets/Brand/rokat.ico"));
        return new WindowIcon(stream);
    }
}
