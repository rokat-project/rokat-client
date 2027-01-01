using Avalonia;
using Avalonia.Controls;
using Rokat.Desktop.Models.Servers;

namespace Rokat.Desktop.Controls.Servers;

/// <summary>Shows the active server icon in the server-list anchor, with the Rokat mark as fallback.</summary>
public sealed partial class ServerTabAnchorIcon : UserControl
{
    public static readonly StyledProperty<IServerArtwork?> ArtworkProperty =
        AvaloniaProperty.Register<ServerTabAnchorIcon, IServerArtwork?>(nameof(Artwork));

    public static readonly StyledProperty<bool> ConnectedProperty =
        AvaloniaProperty.Register<ServerTabAnchorIcon, bool>(nameof(Connected), true);

    public IServerArtwork? Artwork
    {
        get => GetValue(ArtworkProperty);
        set => SetValue(ArtworkProperty, value);
    }

    public bool Connected
    {
        get => GetValue(ConnectedProperty);
        set => SetValue(ConnectedProperty, value);
    }

    public ServerTabAnchorIcon() => InitializeComponent();
}
