using Avalonia.Input;
using Avalonia.Win32.Input;

namespace Rokat.Desktop.Infrastructure.Input;

/// <summary>Converts a shortcut to the single-key combination supported by Windows hotkeys.</summary>
internal readonly record struct GameOverlayShortcut(uint Modifiers, uint VirtualKey)
{
    private const uint Alt = 0x1;
    private const uint Control = 0x2;
    private const uint Shift = 0x4;
    private const uint Windows = 0x8;

    public static bool TryCreate(IEnumerable<Key> keys, out GameOverlayShortcut shortcut)
    {
        shortcut = default;
        var modifiers = 0u;
        var virtualKey = 0;
        foreach (var key in keys)
        {
            switch (ShortcutKeyState.GetModifier(key))
            {
                case KeyModifiers.Alt: modifiers |= Alt; break;
                case KeyModifiers.Control: modifiers |= Control; break;
                case KeyModifiers.Shift: modifiers |= Shift; break;
                case KeyModifiers.Meta: return false;
                case KeyModifiers.None:
                default:
                    if (virtualKey != 0 || key == Key.F12 || !ShortcutKeyState.IsUsable(key)) return false;
                    virtualKey = KeyInterop.VirtualKeyFromKey(key);
                    if (virtualKey is <= 0 or > 0xFF) return false;
                    break;
            }
        }

        if (virtualKey == 0) return false;
        shortcut = new GameOverlayShortcut(modifiers, (uint)virtualKey);
        return true;
    }

    public bool MatchesMessage(nint data)
    {
        var value = unchecked((uint)data);
        return (value & (Alt | Control | Shift | Windows)) == Modifiers && value >> 16 == VirtualKey;
    }
}
