using Avalonia.Threading;

namespace Rokat.Desktop.ViewModels.Video;

/// <summary>Stops video observers and releases stream presentation resources.</summary>
public sealed partial class VideoViewModel
{
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cacheRegistration.Dispose();
        _presenters.Clear();

        _lifetime.Cancel();
        _publisherCancellation?.Cancel();
        _sourceCheckCancellation?.Cancel();
        _sourceRefreshTimer?.Stop();
        if (_sourceRefreshTimer is { } timer) timer.Tick -= OnSourceRefreshTick;
        RetireScreenEncoding();
        _surfaceDemand.Dispose();
        _viewerWatchdog?.Cancel();
        _ = StopPickerPreviewsAsync();
        if (_media?.Video is { } video) video.Changed -= OnVideoChanged;
        if (_media is not null) _media.Changed -= OnMediaSoundStateChanged;

        if (Dispatcher.UIThread.CheckAccess()) ClearPresentation();
        else Dispatcher.UIThread.Post(ClearPresentation);
        return;

        void ClearPresentation()
        {
            LocalCamera = null;
            LocalScreen = null;
            ClearCatalog();
            NotifyCallScreenAvailability();
        }
    }
}
