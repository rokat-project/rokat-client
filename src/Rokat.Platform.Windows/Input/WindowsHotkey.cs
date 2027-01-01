using System.Runtime.InteropServices;

namespace Rokat.Platform.Windows.Input;

/// <summary>Registers a key combination on a window without installing a keyboard hook.</summary>
public static partial class WindowsHotkey
{
    public const uint Message = 0x0312;
    private const uint NoRepeat = 0x4000;

    public static bool TryRegister(nint window, int id, uint modifiers, uint virtualKey) =>
        RegisterHotKey(window, id, modifiers | NoRepeat, virtualKey) != 0;

    public static void Unregister(nint window, int id) => _ = UnregisterHotKey(window, id);

    [LibraryImport("user32.dll")]
    private static partial int RegisterHotKey(nint window, int id, uint modifiers, uint virtualKey);

    [LibraryImport("user32.dll")]
    private static partial int UnregisterHotKey(nint window, int id);
}
