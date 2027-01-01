using Avalonia;
using Avalonia.Controls;
using Rokat.Desktop.Models.Servers;

namespace Rokat.Desktop.Views.Servers;

/// <summary>Renders the same server information header with published or draft artwork.</summary>
public sealed partial class ServerIdentityHeader : UserControl
{
    public static readonly StyledProperty<ViewModels.Servers.ServerDetailsViewModel?> DetailsProperty =
        AvaloniaProperty.Register<ServerIdentityHeader, ViewModels.Servers.ServerDetailsViewModel?>(nameof(Details));

    public static readonly StyledProperty<IServerArtwork?> ArtworkPreviewProperty =
        AvaloniaProperty.Register<ServerIdentityHeader, IServerArtwork?>(nameof(ArtworkPreview));

    public static readonly DirectProperty<ServerIdentityHeader, IServerArtwork?> ArtworkProperty =
        AvaloniaProperty.RegisterDirect<ServerIdentityHeader, IServerArtwork?>(nameof(Artwork), header => header.Artwork);

    private IServerArtwork? _artwork;

    public static readonly StyledProperty<string?> DisplayNameProperty =
        AvaloniaProperty.Register<ServerIdentityHeader, string?>(nameof(DisplayName));

    public static readonly StyledProperty<bool> IsNameEmptyProperty =
        AvaloniaProperty.Register<ServerIdentityHeader, bool>(nameof(IsNameEmpty));

    public static readonly StyledProperty<bool> ShowBrandDotsProperty =
        AvaloniaProperty.Register<ServerIdentityHeader, bool>(nameof(ShowBrandDots));

    public ViewModels.Servers.ServerDetailsViewModel? Details
    {
        get => GetValue(DetailsProperty);
        set => SetValue(DetailsProperty, value);
    }

    public IServerArtwork? ArtworkPreview
    {
        get => GetValue(ArtworkPreviewProperty);
        set => SetValue(ArtworkPreviewProperty, value);
    }

    public IServerArtwork? Artwork => _artwork;

    public string? DisplayName
    {
        get => GetValue(DisplayNameProperty);
        set => SetValue(DisplayNameProperty, value);
    }

    public bool IsNameEmpty
    {
        get => GetValue(IsNameEmptyProperty);
        set => SetValue(IsNameEmptyProperty, value);
    }

    public bool ShowBrandDots
    {
        get => GetValue(ShowBrandDotsProperty);
        set => SetValue(ShowBrandDotsProperty, value);
    }

    public ServerIdentityHeader()
    {
        InitializeComponent();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DetailsProperty || change.Property == ArtworkPreviewProperty)
            SetAndRaise(ArtworkProperty, ref _artwork, ArtworkPreview ?? Details);
    }
}
