using Avalonia.Controls;
using Avalonia.Interactivity;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Confirms the version to apply before a title bar action closes the running client.</summary>
public sealed partial class UpdateRestartWindow : Window
{
    public TextValue Question { get; } = TextValue.Raw("");

    public UpdateRestartWindow() => InitializeComponent();

    internal UpdateRestartWindow(string version) : this()
    {
        Question = TextValue.Resource("UpdatesRestartQuestion", version);
        DataContext = this;
        Opened += (_, _) => Later.Focus();
    }

    private void OnLater(object? sender, RoutedEventArgs args) => Close(false);
    private void OnRestart(object? sender, RoutedEventArgs args) => Close(true);
}
