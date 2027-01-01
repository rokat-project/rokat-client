using Rokat.Desktop.Services.Cache;

namespace Rokat.Desktop.Services.Images;

/// <summary>Owns a control's cancellable preview request and leases while leaving viewport and presentation decisions to the control.</summary>
internal sealed class ImagePreviewLoader(
    Func<bool, bool> canApply,
    Action<FileAttachmentDto, ImagePreview.Lease, bool> show,
    Action clear,
    Action failed,
    Action changed)
{
    private CancellationTokenSource? _request;
    private long _revision;
    private AttachmentPreviewSize? _requestedSize;
    private AttachmentPreviewSize? _displayedSize;

    public ImagePreview.Lease? Preview { get; private set; }
    public bool IsLoading => _request is not null;

    public void Start(FileAttachmentDto attachment,
        AttachmentImageReader read, AttachmentPreviewSize size, bool revalidate = false)
    {
        if (!revalidate && IsLoading && _requestedSize == size) return;
        if (!revalidate && !IsLoading && Preview is { } current && size.Fit(current.SourceSize) ==
            _displayedSize?.Fit(current.SourceSize)) return;
        var revision = ++_revision;
        _requestedSize = size;
        _request?.Cancel();
        var request = _request = new CancellationTokenSource();
        changed();
        _ = LoadAsync(attachment, read, size, request, revision);
    }

    public void Release()
    {
        _revision++;
        _requestedSize = null;
        _request?.Cancel();
        _request = null;
        Clear();
    }

    public void Clear()
    {
        var previous = Preview;
        Preview = null;
        _displayedSize = null;
        try
        {
            clear();
        }
        finally
        {
            previous?.Dispose();
        }
    }

    private async Task LoadAsync(FileAttachmentDto attachment,
        AttachmentImageReader read, AttachmentPreviewSize size, CancellationTokenSource request, long revision)
    {
        ImagePreview.Lease? pending = null;
        try
        {
            pending = await read(attachment, true, request.Token, size);
            if (!IsCurrent() || !canApply(false)) return;
            var refresh = pending.Refresh;
            Show(pending, false);
            pending = null;
            changed();
            if (refresh is null) return;
            pending = await refresh(request.Token);
            if (pending is null || !IsCurrent() || !canApply(true)) return;
            if (ReferenceEquals(Preview?.Image, pending.Image)) return;
            Show(pending, true);
            pending = null;
        }
        // A reader timeout is a failure; only cancellation owned by this request is silent.
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (Preview is not null && ClientCache.CanKeepImage(exception))
        {
            // Keep the previously validated preview if a resize cannot load its replacement.
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (IsCurrent()) failed();
        }
        finally
        {
            pending?.Dispose();
            if (ReferenceEquals(request, _request))
            {
                _request = null;
                _requestedSize = null;
            }

            request.Dispose();
            if (revision == _revision) changed();
        }

        return;

        bool IsCurrent()
        {
            return !request.IsCancellationRequested && revision == _revision;
        }

        void Show(ImagePreview.Lease image, bool refreshed)
        {
            var previous = Preview;
            Preview = image;
            _displayedSize = size;
            try
            {
                show(attachment, image, refreshed);
            }
            finally
            {
                previous?.Dispose();
            }
        }
    }
}
