using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;

namespace Rokat.Desktop.Controls.Servers;

/// <summary>Displays the server banner and icon with the geometry used above the channel list.</summary>
public sealed partial class ServerChannelArtwork : UserControl
{
    public static readonly StyledProperty<Control?> CoverProperty =
        AvaloniaProperty.Register<ServerChannelArtwork, Control?>(nameof(Cover));

    public static readonly StyledProperty<Control?> IconProperty =
        AvaloniaProperty.Register<ServerChannelArtwork, Control?>(nameof(Icon));

    public static readonly StyledProperty<ICommand?> OpenInformationCommandProperty =
        AvaloniaProperty.Register<ServerChannelArtwork, ICommand?>(nameof(OpenInformationCommand));

    public Control? Cover
    {
        get => GetValue(CoverProperty);
        set => SetValue(CoverProperty, value);
    }

    public Control? Icon
    {
        get => GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public ICommand? OpenInformationCommand
    {
        get => GetValue(OpenInformationCommandProperty);
        set => SetValue(OpenInformationCommandProperty, value);
    }

    public ServerChannelArtwork() => InitializeComponent();
}
