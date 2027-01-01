using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Shows the password prompt for connecting to a server.</summary>
public sealed partial class ConnectionPasswordView : UserControl
{
    public ConnectionPasswordView()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
