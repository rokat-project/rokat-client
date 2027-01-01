using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Input;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Reveals icon-only server tabs in the header while preserving keyboard and context-menu access.</summary>
public sealed partial class MainWindow
{
    private bool _serverTabsHovered;
    private bool _serverTabsKeyboardFocus;
    private bool _serverTabsMenuOpen;
    private bool _returningServerTabsFocus;

    private void OnHeaderPointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (args.Handled || !args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (args.Source is Visual source && source.GetVisualAncestors().Prepend(source)
                .TakeWhile(ancestor => !ReferenceEquals(ancestor, sender))
                .OfType<InputElement>().Any(element => element.Focusable)) return;

        // Native caption hit testing swallows hover over empty space. Keep the header client-side
        // and start native window movement explicitly, leaving buttons and server tabs untouched.
        if (args.ClickCount == 2 && CanMaximize && CanResize)
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        else BeginMoveDrag(args);
        args.Handled = true;
    }

    private void OnServerTabsEntered(object? _, PointerEventArgs args)
    {
        _serverTabsHovered = true;
        UpdateServerTabsReveal();
    }

    private void OnServerTabsExited(object? _, PointerEventArgs args)
    {
        _serverTabsHovered = false;
        UpdateServerTabsReveal();
    }

    private void OnServerTabsFocusChanged(object? _, FocusChangedEventArgs args)
    {
        if (_returningServerTabsFocus) return;
        _serverTabsKeyboardFocus = args.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional;
        UpdateServerTabsReveal();
    }

    private void OnServerTabsFocusLost(object? _, RoutedEventArgs args)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!ServerTabsRegion.IsKeyboardFocusWithin) _serverTabsKeyboardFocus = false;
            UpdateServerTabsReveal();
        });
    }

    private void OnOpenServerTabs(object? _, RoutedEventArgs args)
    {
        _serverTabsKeyboardFocus = true;
        UpdateServerTabsReveal();
        ServerTabsList.Focus(NavigationMethod.Tab);
    }

    private void OnServerTabsKeyDown(object? _, KeyEventArgs args)
    {
        if (!ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any) ||
            _serverTabsMenuOpen || _viewModel is { IsServerPanelOpen: true } or { IsHeaderWorkspaceOpen: true }) return;
        _serverTabsKeyboardFocus = false;
        _serverTabsHovered = false;
        ReturnServerTabsFocus(NavigationMethod.Tab);
        UpdateServerTabsReveal();
        args.Handled = true;
    }

    private void OnServerTabsWheel(object? sender, PointerWheelEventArgs args)
    {
        var scroll = ServerTabsList.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (scroll is null || scroll.Extent.Width <= scroll.Viewport.Width) return;
        var delta = Math.Abs(args.Delta.X) > .01 ? args.Delta.X : args.Delta.Y;
        scroll.Offset = new Vector(Math.Clamp(scroll.Offset.X - delta * 48, 0,
            scroll.Extent.Width - scroll.Viewport.Width), 0);
        args.Handled = true;
    }

    private void UpdateServerTabsReveal()
    {
        var shown = _viewModel?.HasChat == false || _serverTabsHovered || _serverTabsKeyboardFocus ||
                    _serverTabsMenuOpen ||
                    _viewModel is { IsServerPanelOpen: true } or { IsHeaderWorkspaceOpen: true };
        if (!shown && ServerTabsTray.IsKeyboardFocusWithin)
            ReturnServerTabsFocus(NavigationMethod.Unspecified);
        UiMotion.SetIsShown(ServerTabsTray, shown);
    }

    private void ReturnServerTabsFocus(NavigationMethod navigation)
    {
        _returningServerTabsFocus = true;
        try
        {
            ServerTabsAnchor.Focus(navigation);
        }
        finally
        {
            _returningServerTabsFocus = false;
        }
    }
}
