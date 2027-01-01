using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Preferences;

namespace Rokat.Desktop.Infrastructure.Input;

/// <summary>Resolves desktop shortcuts in their existing routed handlers and saves user overrides.</summary>
internal static class ShortcutBindings
{
    private static readonly ConditionalWeakTable<TopLevel, ShortcutKeyState> KeyStates = new();
    private static readonly ConditionalWeakTable<KeyEventArgs, ObservedKey> ObservedKeys = new();
    private static readonly Lazy<Dictionary<ShortcutAction, Key[]>> Overrides =
        new(() => ReadOverrides(DesktopShortcutPreferences.Load()));
    private static bool _tracking;
    private static bool _overlayShortcutUnavailable;

    public static void StartTracking()
    {
        if (_tracking) return;
        _tracking = true;
        InputElement.KeyDownEvent.AddClassHandler<TopLevel>(ObserveDown, RoutingStrategies.Tunnel, true);
        InputElement.KeyUpEvent.AddClassHandler<TopLevel>(ObserveUp, RoutingStrategies.Tunnel, true);
    }

    private static void ObserveDown(TopLevel topLevel, KeyEventArgs args)
    {
        if (ObservedKeys.TryGetValue(args, out _)) return;
        var state = KeyStates.GetValue(topLevel, CreateKeyState);
        ObservedKeys.Add(args, new ObservedKey(state, state.ObserveDown(args)));
    }

    private static ShortcutKeyState CreateKeyState(TopLevel topLevel)
    {
        var state = new ShortcutKeyState();
        if (topLevel is WindowBase window) window.Deactivated += (_, _) => state.Clear();
        return state;
    }

    private static void ObserveUp(TopLevel topLevel, KeyEventArgs args)
    {
        if (KeyStates.TryGetValue(topLevel, out var state)) state.ObserveUp(args);
    }

    public static bool Matches(ShortcutAction action, KeyEventArgs args,
        ShortcutDefaultModifiers defaultModifiers = ShortcutDefaultModifiers.Exact)
    {
        if (!Overrides.Value.TryGetValue(action, out var chord))
        {
            var definition = ShortcutCatalog.All[action];
            return (args.Key == definition.Key || args.Key == definition.AlternateKey) && defaultModifiers switch
            {
                ShortcutDefaultModifiers.Any => true,
                ShortcutDefaultModifiers.WithoutShift => !args.KeyModifiers.HasFlag(KeyModifiers.Shift),
                ShortcutDefaultModifiers.IncludesControl => args.KeyModifiers.HasFlag(KeyModifiers.Control),
                _ => args.KeyModifiers == definition.Modifiers
            };
        }

        if (!ObservedKeys.TryGetValue(args, out var observed)) return new ShortcutKeyState().Matches(chord, args);
        if (!observed.State.Matches(chord, args)) return false;
        if (!observed.IsRepeatedKey) return true;
        args.Handled = true;
        return false;
    }

    public static bool MatchesOnce(ShortcutAction action, KeyEventArgs args)
    {
        if (!Matches(action, args)) return false;
        if (!IsRepeat(args)) return true;
        args.Handled = true;
        return false;
    }

    public static bool IsRepeat(KeyEventArgs args) =>
        ObservedKeys.TryGetValue(args, out var observed) && observed.IsRepeatedKey;

    public static string GetDisplay(ShortcutAction action)
    {
        var display = Format(GetKeys(action));
        return !HasOverride(action) && ShortcutCatalog.All[action].AlternateKey is { } alternate
            ? $"{display} / {Format([alternate])}"
            : display;
    }

    public static string Format(IEnumerable<Key> keys) => string.Join(" + ", keys.Select(key => key switch
    {
        Key.LeftCtrl => "Ctrl",
        Key.LeftAlt => "Alt",
        Key.LeftShift => "Shift",
        Key.LWin => "Win",
        Key.Escape => "Esc",
        Key.Enter => "Enter",
        Key.Back => "Backspace",
        Key.PageUp => "Page Up",
        Key.PageDown => "Page Down",
        Key.Left => "←",
        Key.Right => "→",
        Key.Up => "↑",
        Key.Down => "↓",
        Key.OemPlus => "+",
        Key.OemMinus => "-",
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.Add => "Num +",
        Key.Subtract => "Num -",
        >= Key.D0 and <= Key.D9 => ((int)key - (int)Key.D0).ToString(),
        _ => key.ToString()
    }));

    public static bool HasOverride(ShortcutAction action) => Overrides.Value.ContainsKey(action);

    internal static TextValue? GetAvailabilityWarning(ShortcutAction action) =>
        action == ShortcutAction.ToggleGameOverlay && _overlayShortcutUnavailable
            ? TextValue.Resource("ShortcutOverlayUnavailable")
            : null;

    internal static void SetOverlayShortcutUnavailable(bool unavailable)
    {
        if (_overlayShortcutUnavailable == unavailable) return;
        _overlayShortcutUnavailable = unavailable;
        WeakReferenceMessenger.Default.Send(new OverlayShortcutAvailabilityChanged());
    }

    public static TextValue? Assign(ShortcutAction action, IEnumerable<Key> keys)
    {
        if (!ShortcutCatalog.All[action].IsConfigurable) return TextValue.Resource("ShortcutInvalid");
        var chord = Normalize(keys);
        if (chord.Length == 0) return TextValue.Resource("ShortcutInvalid");
        if (action == ShortcutAction.ToggleGameOverlay && !IsValidOverlayShortcut(chord))
            return TextValue.Resource("ShortcutOverlayInvalid");
        if (chord.SequenceEqual(GetDefault(action))) return Reset(action);

        if (UsesTextInput(action) && NeedsCommandModifier(chord))
            return TextValue.Resource("ShortcutNeedsModifier");

        return FindConflict(action, chord, false) ?? Save(action, chord);
    }

    public static TextValue? Reset(ShortcutAction action)
    {
        if (!HasOverride(action)) return null;
        var alternateKey = ShortcutCatalog.All[action].AlternateKey;
        return FindConflict(action, GetDefault(action), true) ??
               (alternateKey is { } alternate ? FindConflict(action, GetDefault(action, alternate), true) : null) ??
               Save(action, null);
    }

    private static TextValue? FindConflict(ShortcutAction action, Key[] chord, bool onlyOverrides)
    {
        var definition = ShortcutCatalog.All[action];
        var conflict = ShortcutCatalog.All.Values.FirstOrDefault(other => other.Action != action &&
            (!onlyOverrides || HasOverride(other.Action)) && CanOverlap(definition, other) &&
            (AreOverlappingChords(chord, GetKeys(other.Action)) ||
             !HasOverride(other.Action) && other.AlternateKey is { } alternate &&
             AreOverlappingChords(chord, GetDefault(other.Action, alternate))));
        return conflict is null ? null : TextValue.Resource("ShortcutConflict", conflict.Label);
    }

    private static bool AreOverlappingChords(Key[] first, Key[] second) => first.All(second.Contains) || second.All(first.Contains);

    private static bool CanOverlap(ShortcutDefinition first, ShortcutDefinition second)
    {
        // The overlay shortcut runs in a game; the other actions run in Rokat's windows.
        if (first.Group == ShortcutGroup.GameOverlay || second.Group == ShortcutGroup.GameOverlay) return false;
        return first.Action == ShortcutAction.Dismiss || second.Action == ShortcutAction.Dismiss ||
               first.Group == ShortcutGroup.Voice || second.Group == ShortcutGroup.Voice ||
               first.Group == second.Group ||
               first.Group is ShortcutGroup.Chat or ShortcutGroup.Markdown &&
               second.Group is ShortcutGroup.Chat or ShortcutGroup.Markdown;
    }

    private static bool UsesTextInput(ShortcutAction action) =>
        ShortcutCatalog.All[action].Group is ShortcutGroup.Voice or ShortcutGroup.Chat or ShortcutGroup.Markdown;

    private static bool IsValidOverlayShortcut(Key[] chord) =>
        GameOverlayShortcut.TryCreate(chord, out _) && !NeedsCommandModifier(chord);

    private static bool NeedsCommandModifier(Key[] chord) =>
        chord.Any(IsWritingKey) && !chord.Any(IsCommandModifier);

    private static bool IsWritingKey(Key key) => key is >= Key.A and <= Key.Z or >= Key.D0 and <= Key.D9 or
        >= Key.NumPad0 and <= Key.Divide or >= Key.Oem1 and <= Key.OemBackslash or Key.Space;

    private static bool IsCommandModifier(Key key) => key is Key.LeftCtrl or Key.LeftAlt or Key.LWin;

    internal static Key[] GetKeys(ShortcutAction action) =>
        Overrides.Value.TryGetValue(action, out var chord) ? chord : GetDefault(action);

    private static Key[] GetDefault(ShortcutAction action, Key? alternate = null)
    {
        var definition = ShortcutCatalog.All[action];
        return Normalize(ShortcutKeyState.ModifierKeys(definition.Modifiers).Append(alternate ?? definition.Key));
    }

    private static Key[] Normalize(IEnumerable<Key> keys) => [.. keys.Where(ShortcutKeyState.IsUsable)
        .Select(ShortcutKeyState.Normalize).Distinct().OrderBy(key => key switch
        {
            Key.LeftCtrl => -4,
            Key.LeftAlt => -3,
            Key.LeftShift => -2,
            Key.LWin => -1,
            _ => (int)key
        })];

    internal static Dictionary<ShortcutAction, Key[]> ReadOverrides(DesktopShortcutPreferences? preferences)
    {
        var overrides = new Dictionary<ShortcutAction, Key[]>();
        if (preferences?.Overrides is not { } saved) return overrides;
        foreach (var (action, keys) in saved)
        {
            if (!ShortcutCatalog.All.TryGetValue(action, out var definition) || !definition.IsConfigurable ||
                keys is not { Length: > 0 } ||
                keys.Any(key => !ShortcutKeyState.IsUsable(key))) continue;
            var chord = Normalize(keys);
            if (action != ShortcutAction.ToggleGameOverlay || IsValidOverlayShortcut(chord))
                overrides.Add(action, chord);
        }
        return overrides;
    }

    private static TextValue? Save(ShortcutAction action, Key[]? chord)
    {
        var saved = new Dictionary<ShortcutAction, Key[]>(Overrides.Value);
        if (chord is null) saved.Remove(action);
        else saved[action] = chord;
        if (!new DesktopShortcutPreferences { Overrides = saved }.Save())
            return TextValue.Resource("ShortcutSaveError");

        if (chord is null) Overrides.Value.Remove(action);
        else Overrides.Value[action] = chord;
        if (action == ShortcutAction.ToggleGameOverlay) SetOverlayShortcutUnavailable(false);
        WeakReferenceMessenger.Default.Send(new ShortcutBindingsChanged());
        return null;
    }

    private sealed record ObservedKey(ShortcutKeyState State, bool IsRepeatedKey);
}

internal sealed record ShortcutBindingsChanged;
internal sealed record OverlayShortcutAvailabilityChanged;
