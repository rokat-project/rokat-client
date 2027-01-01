using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Rokat.Desktop.Services.Images;
using Rokat.Desktop.ViewModels.Servers;

namespace Rokat.Desktop.Views.Servers;

/// <summary>Follows a virtualized row and releases its icon when the row is recycled or scrolls away.</summary>
public sealed class DiscoveryIcon : Image
{
    private ImageViewportObserver? _viewport;
    private CancellationTokenSource? _request;
    private bool _visible;

    public DiscoveryIcon()
    {
        Loaded += (_, _) =>
        {
            // The image itself has zero bounds until the first bitmap arrives.
            var frame = this.GetVisualParent() as Control ?? this;
            _viewport = new ImageViewportObserver(frame, SetVisible);
        };
        Unloaded += (_, _) =>
        {
            _viewport?.Dispose();
            _viewport = null;
            SetVisible(false);
        };
        DataContextChanged += (_, _) => SetVisible(_visible);
    }

    private void SetVisible(bool visible)
    {
        _visible = visible;
        _request?.Cancel();
        _request = null;
        if (Source is Bitmap old)
        {
            Source = null;
            old.Dispose();
        }

        if (!visible || DataContext is not (DiscoveryListingCard { Listing.IconUrl: not null } or
            DiscoveryNetworkCandidate { Candidate.Card.Icon.Length: > 0 })) return;
        if (this.FindAncestorOfType<ServerDiscoveryView>()?.DataContext is ServerDiscoveryViewModel model)
            _ = ShowAsync(model.Icons, DataContext);
    }

    private async Task ShowAsync(DiscoveryIconLoader icons, object row)
    {
        using var request = _request = new CancellationTokenSource();
        var bitmap = await icons.LoadAsync(row, request.Token);
        if (ReferenceEquals(_request, request))
        {
            _request = null;
            Source = bitmap;
        }
        else bitmap?.Dispose();
    }
}
