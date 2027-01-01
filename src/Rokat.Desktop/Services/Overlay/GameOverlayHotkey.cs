using Avalonia.Controls;
using Avalonia.Threading;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Platform.Windows.Input;
using Serilog;

namespace Rokat.Desktop.Services.Overlay;

/// <summary>Owns the overlay window's hotkey registration on the UI thread.</summary>
internal sealed class GameOverlayHotkey : IDisposable
{
    private const int Id = 1;
    private readonly Window _window;
    private readonly nint _handle;
    private readonly Action _toggle;
    private readonly ILogger _logger;
    private GameOverlayShortcut? _requested;
    private bool _registered;
    private int _revision;

    public GameOverlayHotkey(Window window, nint handle, Action toggle, ILogger logger)
    {
        _window = window;
        _handle = handle;
        _toggle = toggle;
        _logger = logger;
        Win32Properties.AddWndProcHookCallback(window, ObserveWindowMessage);
    }

    public void Update(GameOverlayShortcut? shortcut)
    {
        if (_requested == shortcut) return;
        ++_revision;
        if (_registered) WindowsHotkey.Unregister(_handle, Id);
        _requested = shortcut;
        _registered = shortcut is { } chord && WindowsHotkey.TryRegister(_handle, Id, chord.Modifiers, chord.VirtualKey);
        if (!shortcut.HasValue) return;

        ShortcutBindings.SetOverlayShortcutUnavailable(!_registered);
        if (!_registered) _logger.Warning("Could not register the game overlay shortcut");
    }

    private nint ObserveWindowMessage(nint window, uint message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != WindowsHotkey.Message || wParam != Id || !_registered ||
            _requested is not { } shortcut || !shortcut.MatchesMessage(lParam)) return 0;

        var revision = _revision;
        handled = true;
        Dispatcher.UIThread.Post(() =>
        {
            if (_registered && _revision == revision) _toggle();
        });
        return 0;
    }

    public void Dispose()
    {
        Update(null);
        Win32Properties.RemoveWndProcHookCallback(_window, ObserveWindowMessage);
    }
}
