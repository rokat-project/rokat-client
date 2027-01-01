using Avalonia.Input;

namespace Rokat.Desktop.Infrastructure.Input;

/// <summary>Tracks non-modifier keys in one keyboard route and reconciles modifiers with each event.</summary>
internal sealed class ShortcutKeyState
{
    private readonly HashSet<Key> _held = [];

    public bool ObserveDown(KeyEventArgs args) => IsUsable(args.Key) && !_held.Add(args.Key);
    public void ObserveUp(KeyEventArgs args) => _held.Remove(args.Key);
    public void Clear() => _held.Clear();

    public bool Matches(Key[] chord, KeyEventArgs args)
    {
        var modifiers = args.KeyModifiers | GetModifier(args.Key);
        var heldCount = _held.Count(key => GetModifier(key) == KeyModifiers.None);
        if (GetModifier(args.Key) == KeyModifiers.None && !_held.Contains(args.Key)) heldCount++;

        var chordModifiers = KeyModifiers.None;
        var chordCount = 0;
        foreach (var key in chord)
        {
            var modifier = GetModifier(key);
            chordModifiers |= modifier;
            if (modifier != KeyModifiers.None) continue;
            chordCount++;
            if (key != args.Key && !_held.Contains(key)) return false;
        }

        return chordCount == heldCount && chordModifiers == modifiers && IsUsable(args.Key);
    }

    public static Key Normalize(Key key) => key switch
    {
        Key.RightCtrl => Key.LeftCtrl,
        Key.RightShift => Key.LeftShift,
        Key.RightAlt => Key.LeftAlt,
        Key.RWin => Key.LWin,
        _ => key
    };

    public static KeyModifiers GetModifier(Key key) => Normalize(key) switch
    {
        Key.LeftCtrl => KeyModifiers.Control,
        Key.LeftShift => KeyModifiers.Shift,
        Key.LeftAlt => KeyModifiers.Alt,
        Key.LWin => KeyModifiers.Meta,
        _ => KeyModifiers.None
    };

    public static IEnumerable<Key> ModifierKeys(KeyModifiers modifiers)
    {
        if (modifiers.HasFlag(KeyModifiers.Control)) yield return Key.LeftCtrl;
        if (modifiers.HasFlag(KeyModifiers.Alt)) yield return Key.LeftAlt;
        if (modifiers.HasFlag(KeyModifiers.Shift)) yield return Key.LeftShift;
        if (modifiers.HasFlag(KeyModifiers.Meta)) yield return Key.LWin;
    }

    public static bool IsUsable(Key key) => key is not (Key.None or Key.ImeProcessed or Key.DeadCharProcessed or Key.System) &&
                                            Enum.IsDefined(key);
}
