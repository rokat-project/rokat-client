using Rokat.Client.Core.Connections;
using Windows.Win32;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace Rokat.Platform.Windows.Input;

/// <summary>Measures keyboard and pointer inactivity for the current Windows desktop session.</summary>
public sealed class WindowsSystemActivitySource : ISystemActivitySource
{
    public unsafe TimeSpan? GetIdleTime()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)sizeof(LASTINPUTINFO) };
        if (!PInvoke.GetLastInputInfo(&info)) return null;
        return TimeSpan.FromMilliseconds(unchecked(PInvoke.GetTickCount() - info.dwTime));
    }
}
