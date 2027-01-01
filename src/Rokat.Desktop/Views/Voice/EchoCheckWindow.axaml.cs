using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Rokat.Desktop.Views.Voice;

/// <summary>Hosts the acoustic echo probe and its measurements separately from microphone speech diagnostics.</summary>
public sealed partial class EchoCheckWindow : Window
{
    public EchoCheckWindow()
    {
        InitializeComponent();
    }

    private void OnClose(object? sender, RoutedEventArgs args)
    {
        Close();
    }
}
