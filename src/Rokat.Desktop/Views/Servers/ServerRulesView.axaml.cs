using Avalonia;
using Avalonia.Controls;

namespace Rokat.Desktop.Views.Servers;

/// <summary>Displays published server rules as information with shared application styling.</summary>
public sealed partial class ServerRulesView : UserControl
{
    public static readonly StyledProperty<string> RulesProperty =
        AvaloniaProperty.Register<ServerRulesView, string>(nameof(Rules), string.Empty);

    public string Rules
    {
        get => GetValue(RulesProperty);
        set => SetValue(RulesProperty, value);
    }

    public ServerRulesView()
    {
        InitializeComponent();
    }
}
