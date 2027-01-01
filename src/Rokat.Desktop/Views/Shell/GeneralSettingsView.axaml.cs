using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Rokat.Desktop.Localization;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Displays the application and cache preferences.</summary>
public sealed partial class GeneralSettingsView : UserControl
{
    public GeneralSettingsView()
    {
        InitializeComponent();
        // A click or keyboard confirmation on the already selected tile does not
        // change SelectedIndex, but should still persist an explicit preference.
        LanguagePicker.AddHandler(PointerPressedEvent, (_, args) =>
        {
            if (args.GetCurrentPoint(LanguagePicker).Properties.IsLeftButtonPressed &&
                args.Source is Visual visual &&
                visual.FindAncestorOfType<ListBoxItem>(includeSelf: true) is { IsSelected: true })
                LocalizationService.Current.ConfirmLanguage();
        }, RoutingStrategies.Tunnel, true);
        LanguagePicker.AddHandler(KeyDownEvent, (_, args) =>
        {
            if (args.Key is Key.Enter or Key.Space &&
                LanguagePicker.SelectedItem is ListBoxItem { IsSelected: true })
                LocalizationService.Current.ConfirmLanguage();
        }, RoutingStrategies.Tunnel, true);
    }

    private void OnWindowsStartupCheckedChanged(object? sender, RoutedEventArgs _)
    {
        if (sender is not ToggleSwitch
            { IsChecked: { } enabled, DataContext: ViewModels.Shell.GeneralSettingsViewModel settings } toggle ||
            settings.TrySetWindowsStartup(enabled)) return;

        // Restore the saved value after the switch finishes processing the input change.
        Dispatcher.UIThread.Post(() =>
            BindingOperations.GetBindingExpressionBase(toggle, ToggleButton.IsCheckedProperty)?.UpdateTarget());
    }
}
