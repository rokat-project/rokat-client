using Avalonia;
using Avalonia.Controls;
using Rokat.Desktop.Models.Servers;

namespace Rokat.Desktop.Views.Servers;

/// <summary>Displays published server decoration, rules, actual media ceilings and measured application latency.</summary>
public sealed partial class ServerDetailsView : UserControl
{
    public static readonly StyledProperty<bool> ShowHeaderActionsProperty =
        AvaloniaProperty.Register<ServerDetailsView, bool>(nameof(ShowHeaderActions), true);

    public static readonly StyledProperty<bool> ShowBrandDotsProperty =
        AvaloniaProperty.Register<ServerDetailsView, bool>(nameof(ShowBrandDots));

    public static readonly StyledProperty<IServerArtwork?> ArtworkPreviewProperty =
        AvaloniaProperty.Register<ServerDetailsView, IServerArtwork?>(nameof(ArtworkPreview));

    public bool ShowHeaderActions
    {
        get => GetValue(ShowHeaderActionsProperty);
        set => SetValue(ShowHeaderActionsProperty, value);
    }

    public bool ShowBrandDots
    {
        get => GetValue(ShowBrandDotsProperty);
        set => SetValue(ShowBrandDotsProperty, value);
    }

    public IServerArtwork? ArtworkPreview
    {
        get => GetValue(ArtworkPreviewProperty);
        set => SetValue(ArtworkPreviewProperty, value);
    }

    public ServerDetailsView() => InitializeComponent();
}
