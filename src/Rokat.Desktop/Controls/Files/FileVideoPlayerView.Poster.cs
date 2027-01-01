using Avalonia.Media.Imaging;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.Controls.Files;

/// <summary>Loads authorized server PNG posters through the shared cache and releases leases with their visual scope.</summary>
public sealed partial class FileVideoPlayerView
{
    private CancellationTokenSource? _posterRequest;
    private ImagePreview.Lease? _poster;
    private Bitmap? PosterBitmap => _poster?.Image;
    private Task _posterWork = Task.CompletedTask;
    private AttachmentPreviewViewport? _posterViewport;
    private AttachmentPreviewSize? _posterRequestedSize;
    private AttachmentPreviewSize? _posterDisplayedSize;
    private AttachmentPreviewSize? _posterFailedSize;
    private bool _attached, _inViewport;

    private void TryLoadPoster()
    {
        if (IsAudio || !_attached || (!_inViewport && _fullscreen is null) || !IsAccessAllowed ||
            _starting || _player is not null || ClientCache.Shared.IsClearing || ReadPoster is not { } read ||
            AttachmentPreviewSize.From(VideoCanvas) is not { } size || _posterRequestedSize == size ||
            _posterFailedSize == size) return;
        if (_posterRequest is null && _poster is { } current && size.Fit(current.SourceSize) ==
            _posterDisplayedSize?.Fit(current.SourceSize)) return;
        _posterRequestedSize = size;
        _posterRequest?.Cancel();
        var request = _posterRequest = new CancellationTokenSource();
        PosterPlaceholder.IsVisible = PosterBitmap is null;
        _posterWork = LoadPosterAsync(read, size, request);
    }

    private async Task LoadPosterAsync(Func<AttachmentPreviewSize, CancellationToken, Task<ImagePreview.Lease>> read,
        AttachmentPreviewSize size, CancellationTokenSource request)
    {
        ImagePreview.Lease? image = null;

        try
        {
            image = await read(size, request.Token);
            if (!IsCurrent()) return;
            var refresh = image.Refresh;
            Show();
            if (refresh is null) return;
            image = await refresh(request.Token);
            if (image is null || !IsCurrent()) return;
            Show();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (_poster is not null && ClientCache.CanKeepImage(exception))
        {
            // Keep the previous poster when a larger or smaller rendition is temporarily unavailable.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Failed access revalidation must also discard a previously displayed cached poster.
            if (IsCurrent())
            {
                VideoImage.Source = null;
                _poster?.Dispose();
                _poster = null;
                _posterDisplayedSize = null;
                _posterFailedSize = size;
            }
        }
        finally
        {
            image?.Dispose();
            if (ReferenceEquals(_posterRequest, request))
            {
                _posterRequest = null;
                _posterRequestedSize = null;
                PosterPlaceholder.IsVisible = false;
            }

            request.Dispose();
        }
        return;

        bool IsCurrent()
        {
            return !request.IsCancellationRequested && ReferenceEquals(_posterRequest, request) && _attached &&
                   (_inViewport || _fullscreen is not null) && IsAccessAllowed && _player is null &&
                   !_starting;
        }

        void Show()
        {
            var previous = _poster;
            _poster = image;
            _posterDisplayedSize = size;
            _posterFailedSize = null;
            image = null;
            VideoImage.Source = PosterBitmap;
            PosterPlaceholder.IsVisible = false;
            previous?.Dispose();
        }
    }

    private void CancelPoster(bool release)
    {
        PosterPlaceholder.IsVisible = false;
        var request = _posterRequest;
        _posterRequest = null;
        request?.Cancel();
        _posterRequestedSize = null;
        _posterFailedSize = null;
        if (!release) return;
        if (ReferenceEquals(VideoImage.Source, PosterBitmap)) VideoImage.Source = null;
        _poster?.Dispose();
        _poster = null;
        _posterDisplayedSize = null;
    }

    private void OnPosterCacheClearing()
    {
        CancelPoster(true);
    }

    private void OnPosterCacheCleared()
    {
        TryLoadPoster();
    }
}
