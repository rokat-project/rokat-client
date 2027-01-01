using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Rokat.Desktop.Models.Servers;

namespace Rokat.Desktop.Controls.Servers;

/// <summary>Shows the server menu and identity above the channel list and in the appearance preview.</summary>
public sealed partial class ServerChannelHeader : UserControl
{
    public static readonly StyledProperty<IServerArtwork?> ArtworkProperty =
        AvaloniaProperty.Register<ServerChannelHeader, IServerArtwork?>(nameof(Artwork));

    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<ServerChannelHeader, string?>(nameof(Title));

    public static readonly StyledProperty<bool> IsInteractiveProperty =
        AvaloniaProperty.Register<ServerChannelHeader, bool>(nameof(IsInteractive), true);

    public IServerArtwork? Artwork
    {
        get => GetValue(ArtworkProperty);
        set => SetValue(ArtworkProperty, value);
    }

    public string? Title
    {
        get => GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public bool IsInteractive
    {
        get => GetValue(IsInteractiveProperty);
        set => SetValue(IsInteractiveProperty, value);
    }

    public event EventHandler<RoutedEventArgs>? MenuRequested;

    internal Button MenuButton => ServerMenu;

    public ServerChannelHeader() => InitializeComponent();

    private void OnMenuClick(object? sender, RoutedEventArgs args) => MenuRequested?.Invoke(sender, args);
}
