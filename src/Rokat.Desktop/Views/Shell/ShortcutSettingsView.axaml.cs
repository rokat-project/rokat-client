using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.ViewModels.Shell;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Records the currently held shortcut keys while the selected settings button has focus.</summary>
public sealed partial class ShortcutSettingsView : UserControl
{
    private readonly HashSet<Key> _keys = [];
    private ShortcutSettingRow? _recording;
    private Button? _captureButton;
    private WindowBase? _window;

    public ShortcutSettingsView()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnCaptureKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnCaptureKeyUp, RoutingStrategies.Tunnel);
        AttachedToVisualTree += (_, _) =>
        {
            WeakReferenceMessenger.Default.Register<ShortcutSettingsView, OverlayShortcutAvailabilityChanged>(this,
                static (view, _) => view.RefreshAvailability());
            RefreshAvailability();
            _window = TopLevel.GetTopLevel(this) as WindowBase;
            if (_window is { } window) window.Deactivated += OnWindowDeactivated;
        };
        DetachedFromVisualTree += (_, _) =>
        {
            WeakReferenceMessenger.Default.UnregisterAll(this);
            if (_window is { } window) window.Deactivated -= OnWindowDeactivated;
            _window = null;
            CancelCapture();
        };
        DataContextChanged += (_, _) => RefreshAvailability();
    }

    private void RefreshAvailability() =>
        (DataContext as ShortcutSettingsViewModel)?.RefreshAvailability();

    private void OnWindowDeactivated(object? sender, EventArgs args) => CancelCapture();

    private void OnCategoryChanged(object? sender, SelectionChangedEventArgs args) => CancelCapture();

    private void OnCaptureClick(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: ShortcutSettingRow row } button) return;
        var wasRecording = ReferenceEquals(_recording, row);
        CancelCapture();
        if (wasRecording || !button.Focus()) return;
        _captureButton = button;
        _recording = row;
        row.Begin();
    }

    private void OnCaptureLostFocus(object? sender, RoutedEventArgs args)
    {
        if (ReferenceEquals(sender, _captureButton)) CancelCapture();
    }

    private void OnResetClick(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: ShortcutSettingRow row } button) return;
        row.Reset();
        if (!row.CanReset && button.Parent is Panel panel)
            panel.Children.OfType<Button>().FirstOrDefault(item => item.Classes.Contains("shortcutCapture"))?.Focus();
    }

    private void OnCaptureKeyDown(object? sender, KeyEventArgs args)
    {
        var key = ShortcutKeyState.Normalize(args.Key);
        if (_captureButton?.IsFocused != true) return;
        if (_recording is null)
        {
            if (_keys.Contains(key)) args.Handled = true;
            return;
        }

        args.Handled = true;
        if (key == Key.Escape && _keys.Count == 0 && args.KeyModifiers == KeyModifiers.None)
        {
            CancelCapture();
            return;
        }
        if (!ShortcutKeyState.IsUsable(key)) return;

        _keys.UnionWith(ShortcutKeyState.ModifierKeys(args.KeyModifiers));
        _keys.Add(key);
        _recording.ShowCapture(_keys);
    }

    private void OnCaptureKeyUp(object? sender, KeyEventArgs args)
    {
        var key = ShortcutKeyState.Normalize(args.Key);
        if (_captureButton?.IsFocused != true || !_keys.Contains(key)) return;

        args.Handled = true;
        if (_recording is { } recording)
        {
            _recording = null;
            recording.Finish(_keys);
        }
        _keys.Remove(key);
    }

    private void CancelCapture()
    {
        _recording?.Refresh();
        _recording = null;
        _captureButton = null;
        _keys.Clear();
    }
}
