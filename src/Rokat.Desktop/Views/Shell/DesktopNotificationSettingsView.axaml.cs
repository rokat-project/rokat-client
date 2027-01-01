using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Presents the local desktop notification controls.</summary>
public sealed partial class DesktopNotificationSettingsView : UserControl
{
    public DesktopNotificationSettingsView()
    {
        AvaloniaXamlLoader.Load(this);
    }

    private void OnPositionPickerKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not ListBox { SelectedIndex: >= 0 } picker || e.KeyModifiers != KeyModifiers.None ||
            e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return;

        const int columns = 2;
        var index = picker.SelectedIndex;
        var next = e.Key switch
        {
            Key.Left when index % columns != 0 => index - 1,
            Key.Right when index % columns != columns - 1 => index + 1,
            Key.Up => index - columns,
            Key.Down => index + columns,
            _ => index
        };

        e.Handled = true;
        if (next == index || next < 0 || next >= picker.ItemCount ||
            picker.ContainerFromIndex(next) is not ListBoxItem { IsEffectivelyEnabled: true } item) return;

        picker.SelectedIndex = next;
        item.Focus(NavigationMethod.Directional);
    }
}
