using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Rokat.Desktop.Controls.Shell;

/// <summary>Provides in-window caption buttons and follows the host window's state and capabilities.</summary>
public sealed partial class WindowControls : UserControl
{
    private Window? _window;

    public WindowControls()
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this) as Window;
        if (_window is not null) _window.PropertyChanged += OnWindowPropertyChanged;
        UpdateButtons();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_window is not null) _window.PropertyChanged -= OnWindowPropertyChanged;
        _window = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty || e.Property == Window.CanMinimizeProperty ||
            e.Property == Window.CanMaximizeProperty || e.Property == Window.CanResizeProperty)
            UpdateButtons();
    }

    private void UpdateButtons()
    {
        var maximized = _window?.WindowState == WindowState.Maximized;
        MinimizeButton.IsVisible = _window?.CanMinimize == true;
        MaximizeButton.IsVisible = !maximized;
        RestoreButton.IsVisible = maximized;
        MaximizeButton.IsEnabled = RestoreButton.IsEnabled = _window is { CanMaximize: true, CanResize: true };
    }

    private void OnMinimize(object? sender, RoutedEventArgs e)
    {
        if (_window is { CanMinimize: true }) _window.WindowState = WindowState.Minimized;
    }

    private void OnMaximize(object? sender, RoutedEventArgs e)
    {
        if (_window is not { CanMaximize: true, CanResize: true }) return;
        _window.WindowState = _window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnClose(object? sender, RoutedEventArgs e)
    {
        _window?.Close();
    }
}
