using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Displays theme and readability settings and restores the selected theme when a list is rebuilt.</summary>
public sealed partial class InterfaceSettingsView : UserControl
{
    public InterfaceSettingsView()
    {
        InitializeComponent();
    }

    private void OnThemeSelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (sender is not ListBox { SelectedItem: null, DataContext: ViewModels.Shell.InterfaceSettingsViewModel model } themes ||
            !themes.Items.Contains(model.SelectedTheme))
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (this.IsAttachedToVisualTree() && ReferenceEquals(themes.DataContext, model) &&
                themes.SelectedItem is null && themes.Items.Contains(model.SelectedTheme))
                themes.SelectedItem = model.SelectedTheme;
        });
    }
}
