using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;

namespace Rokat.Desktop.ViewModels.Files;

/// <summary>Owns the selected image session and its asynchronous download state.</summary>
internal sealed partial class ImageViewerViewModel : ObservableObject
{
    private IReadOnlyList<FileAttachmentDto> _images = [];
    private Func<FileAttachmentDto, CancellationToken, Task>? _download;
    private long _revision;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDownload))]
    private partial bool IsDownloading { get; set; }

    [ObservableProperty]
    public partial TextValue? DownloadFailureText { get; private set; }

    public FileAttachmentDto? CurrentAttachment =>
        _images.Count > 0 ? _images[Index] : null;

    public int Index { get; private set; }
    public int ImageCount => _images.Count;
    public bool HasMultipleImages => _images.Count > 1;
    public bool CanNavigatePrevious => Index > 0;
    public bool CanNavigateNext => Index + 1 < _images.Count;
    public bool CanDownload => CurrentAttachment is { IsUnavailable: false } && _download is not null &&
                               !IsDownloading;

    [RelayCommand]
    private void DismissDownloadFailure() => DownloadFailureText = null;

    public void Open(IReadOnlyList<FileAttachmentDto> images, int index,
        Func<FileAttachmentDto, CancellationToken, Task> download)
    {
        ArgumentNullException.ThrowIfNull(images);
        ArgumentNullException.ThrowIfNull(download);
        if (index < 0 || index >= images.Count || images.Any(image => !AttachmentImageInfo.IsImage(image)))
            throw new ArgumentException("The viewer requires images from one message and a valid selected index.",
                nameof(images));

        _images = (FileAttachmentDto[])[.. images];
        Index = index;
        _download = download;
        ResetDownloadState();
        NotifySelectionChanged();
    }

    public bool TryNavigate(int direction)
    {
        var next = Index + direction;
        if (next < 0 || next >= _images.Count) return false;

        Index = next;
        ResetDownloadState();
        NotifySelectionChanged();
        return true;
    }

    public async Task DownloadAsync(CancellationToken cancellationToken)
    {
        if (!CanDownload || CurrentAttachment is not { } attachment || _download is not { } download) return;

        var revision = _revision;
        IsDownloading = true;
        DownloadFailureText = null;
        try
        {
            await download(attachment, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (revision == _revision) DownloadFailureText = TextValue.Resource("FileDownloadFailed");
        }
        finally
        {
            if (revision == _revision) IsDownloading = false;
        }
    }

    private void ResetDownloadState()
    {
        _revision++;
        IsDownloading = false;
        DownloadFailureText = null;
    }

    public void Close()
    {
        _images = [];
        _download = null;
        Index = 0;
        ResetDownloadState();
        NotifySelectionChanged();
    }

    private void NotifySelectionChanged()
    {
        OnPropertyChanged(nameof(CurrentAttachment));
        OnPropertyChanged(nameof(HasMultipleImages));
        OnPropertyChanged(nameof(CanNavigatePrevious));
        OnPropertyChanged(nameof(CanNavigateNext));
        OnPropertyChanged(nameof(CanDownload));
    }
}
