namespace Rokat.Desktop.ViewModels.Video;

/// <summary>Retires cached static video snapshots and picker previews while leaving active publications and playback running.</summary>
public sealed partial class VideoViewModel
{
    private readonly IDisposable _cacheRegistration;

    private void ResumeImageLoading()
    {
        UpdatePickerPreviews();
    }

    private async Task ClearImageCachesAsync()
    {
        _presenters.RemoveSnapshots();

        foreach (var tile in RemoteStreams.Where(tile => !tile.IsLocal)) tile.Dispose();
        await StopPickerPreviewsAsync();
        if (_media?.Video is { } video) await video.ClearThumbnailCacheAsync(_lifetime.Token);
    }
}
