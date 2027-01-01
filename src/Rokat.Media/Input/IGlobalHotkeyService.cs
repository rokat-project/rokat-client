namespace Rokat.Media.Input;

/// <summary>Observes one explicitly enabled global hold binding without storing input.</summary>
public interface IGlobalHotkeyService : IAsyncDisposable, IPushToTalkLatch
{
    GlobalHotkeyKey Key { get; }
    IReadOnlyList<GlobalHotkeyKey> Keys => [Key];
    bool IsEnabled { get; }
    bool IsPressed { get; }
    Exception? Failure { get; }

    PushToTalkLatchSnapshot IPushToTalkLatch.Current =>
        new(0, 0, Key, IsEnabled, IsPressed, Failure, Keys);

    /// <summary>Reports the latest state on a worker thread; subscribers must marshal UI updates.</summary>
    event EventHandler<GlobalHotkeyStateChangedEventArgs>? StateChanged;

    /// <summary>Resets the hold state and observes the new binding only after a fresh press.</summary>
    Task ConfigureAsync(GlobalHotkeyKey key, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>Observes the hold binding only while every configured input is held.</summary>
    Task ConfigureAsync(IReadOnlyList<GlobalHotkeyKey> keys, bool enabled,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return keys.Count != 1
            ? throw new NotSupportedException("This hotkey service does not support multi-input bindings.")
            : ConfigureAsync(keys[0], enabled, cancellationToken);
    }
}

/// <summary>Platform-independent keyboard and mouse inputs that can be held for push-to-talk.</summary>
public enum GlobalHotkeyKey
{
    F1,
    F2,
    F3,
    F4,
    F5,
    F6,
    F7,
    F8,
    F9,
    F10,
    F11,
    F12,
    F13,
    F14,
    F15,
    F16,
    F17,
    F18,
    F19,
    F20,
    F21,
    F22,
    F23,
    F24,
    A,
    B,
    C,
    D,
    E,
    F,
    G,
    H,
    I,
    J,
    K,
    L,
    M,
    N,
    O,
    P,
    Q,
    R,
    S,
    T,
    U,
    V,
    W,
    X,
    Y,
    Z,
    Digit0,
    Digit1,
    Digit2,
    Digit3,
    Digit4,
    Digit5,
    Digit6,
    Digit7,
    Digit8,
    Digit9,
    Space,
    Tab,
    CapsLock,
    LeftControl,
    RightControl,
    LeftShift,
    RightShift,
    LeftAlt,
    RightAlt,
    Enter,
    Backspace,
    Delete,
    Insert,
    Home,
    End,
    PageUp,
    PageDown,
    ArrowLeft,
    ArrowRight,
    ArrowUp,
    ArrowDown,
    NumLock,
    ScrollLock,
    PrintScreen,
    Pause,
    NumPad0,
    NumPad1,
    NumPad2,
    NumPad3,
    NumPad4,
    NumPad5,
    NumPad6,
    NumPad7,
    NumPad8,
    NumPad9,
    NumPadAdd,
    NumPadSubtract,
    NumPadMultiply,
    NumPadDivide,
    NumPadDecimal,
    Backquote,
    Backslash,
    BracketLeft,
    BracketRight,
    Comma,
    Equal,
    Minus,
    Period,
    Quote,
    Semicolon,
    Slash,
    MouseRight,
    MouseMiddle,
    MouseX1,
    MouseX2
}

/// <summary>Describes the latest enabled, pressed and failure state of the global hold binding.</summary>
public class GlobalHotkeyStateChangedEventArgs(
    IReadOnlyList<GlobalHotkeyKey> keys,
    bool isEnabled,
    bool isPressed,
    Exception? failure = null) : EventArgs
{
    public IReadOnlyList<GlobalHotkeyKey> Keys { get; } = keys;
    public bool IsEnabled { get; } = isEnabled;
    public bool IsPressed { get; } = isPressed;
    public Exception? Failure { get; } = failure;
}
