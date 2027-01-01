using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Shows the address validation and save form for adding a server.</summary>
public sealed partial class AddServerView : UserControl
{
    public AddServerView() => InitializeComponent();

    private void OnReturnFocusToAddress(object? sender, RoutedEventArgs args) => AddServerAddress.Focus();
}
