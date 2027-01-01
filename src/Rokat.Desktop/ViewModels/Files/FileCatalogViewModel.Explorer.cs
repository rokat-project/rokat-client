using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.ViewModels.Files;

/// <summary>Keeps explorer navigation tied to actual server parents and binds reads to the current catalog access lifetime.</summary>
public sealed partial class FileCatalogViewModel
{
    private CancellationTokenSource _catalogAccess = new();
    private DownloadFileSaver? _downloadSaver;

    internal void SetDownloadFileSaver(DownloadFileSaver saver)
    {
        _downloadSaver = saver;
        DownloadFileCommand.NotifyCanExecuteChanged();
        PrimaryActionCommand.NotifyCanExecuteChanged();
    }

    internal void ClearDownloadFileSaver(DownloadFileSaver saver)
    {
        if (!ReferenceEquals(_downloadSaver, saver)) return;
        _downloadSaver = null;
        DownloadFileCommand.NotifyCanExecuteChanged();
        PrimaryActionCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanDownloadFile), AllowConcurrentExecutions = true)]
    private async Task DownloadFileAsync(CatalogTileItem? item)
    {
        if (!CanDownloadFile(item) || item?.File is not { } file || _downloadSaver is not { } saver) return;
        var accessRevision = AccessRevision;
        try
        {
            await SaveDownloadAsync(file, saver, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (!_lifetime.IsCancellationRequested && AccessRevision == accessRevision) ShowError(exception);
        }
    }

    private bool CanDownloadFile(CatalogTileItem? item) => !_lifetime.IsCancellationRequested && !Busy && CanRead &&
        item is { File: not null } && Items.Contains(item) && _downloadSaver is not null;

    internal Task<string> SaveDownloadAsync(CatalogFileDto file, CancellationToken cancellationToken = default)
    {
        return SaveDownloadAsync(file, _downloadSaver ??
            throw new InvalidOperationException("File downloads are not attached to the catalog view."), cancellationToken);
    }

    public void ClearDataCache()
    {
        ++_folderRevision;
        ResetCatalog();
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void ResetCatalog()
    {
        Downloads.CancelCatalogDownloads();
        CloseCatalogAccess();
        Folders.Clear();
        Files.Clear();
        Items.Clear();
        _tree.Clear();
        SelectedItem = null;
        SelectedFile = null;
        SelectedFolder = null;
        CurrentFolderId = null;
        Search = string.Empty;
        _tree.ShowPath(CurrentFolderId);
    }

    private bool _selectingTile;

    [ObservableProperty] public partial long AccessRevision { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LocationText))]
    [NotifyCanExecuteChangedFor(nameof(UpCommand))]
    public partial Guid? CurrentFolderId { get; private set; }

    public AttachmentImageReader ReadImage { get; }

    private bool CanReadCatalogFile(CatalogFileDto file, long revision)
    {
        return !_lifetime.IsCancellationRequested && IsOpen && CanRead && AccessRevision == revision &&
               ContainsPublication(file);
    }

    private bool ContainsPublication(CatalogFileDto file) =>
        Files.Any(item => item.CatalogFileId == file.CatalogFileId && item.FileId == file.FileId &&
                          item.Version == file.Version);

    private Task NavigateAsync(Guid? folderId)
    {
        return RunAsync(async () =>
        {
            if (!CanRead || folderId == CurrentFolderId) return;
            InvalidateCatalogAccess();
            CurrentFolderId = folderId;
            _tree.ShowPath(CurrentFolderId);
            SelectedItem = null;
            SelectedFile = null;
            SelectedFolder = null;
            Items.Clear();
            Files.Clear();
            Folders.Clear();
            Search = string.Empty;
            await LoadCatalogAsync(++_folderRevision, CurrentFolderId, CatalogRead.Navigation);
        });
    }

    private void InvalidateCatalogAccess()
    {
        var previous = _catalogAccess;
        _catalogAccess = new CancellationTokenSource();
        AccessRevision++;
        previous.Cancel();
        previous.Dispose();
    }

    private void CloseCatalogAccess()
    {
        if (IsOpen) IsOpen = false;
        else InvalidateCatalogAccess();
    }

    partial void OnIsOpenChanged(bool value)
    {
        if (value) return;
        InvalidateCatalogAccess();
        // Detach only a retired read. Edits still own Busy until the write completes.
        EndNavigation();
    }

    partial void OnSelectedItemChanged(CatalogTileItem? value)
    {
        if (_selectingTile) return;
        _selectingTile = true;
        try
        {
            SelectedFile = value?.File;
            SelectedFolder = value?.Folder;
        }
        finally
        {
            _selectingTile = false;
        }
    }

    private void SynchronizeTileSelection()
    {
        if (_selectingTile) return;
        _selectingTile = true;
        try
        {
            SelectedItem = Items.FirstOrDefault(item =>
                SelectedFile is { } file
                    ? item.File?.CatalogFileId == file.CatalogFileId
                    : SelectedFolder is { } folder && item.Folder?.FolderId == folder.FolderId);
        }
        finally
        {
            _selectingTile = false;
        }
    }

    public async Task<ImagePreview.Lease> ReadCatalogImageAsync(FileAttachmentDto reference, bool preview,
        CancellationToken cancellationToken, AttachmentPreviewSize? size = null)
    {
        preview |= reference.IsAnimated || AttachmentImageInfo.IsGif(reference);

        (CatalogFileDto File, string Token, long Revision, CancellationToken Cancellation) CaptureAccess()
        {
            cancellationToken.ThrowIfCancellationRequested();
            var found = Files.FirstOrDefault(item =>
                item.CatalogFileId == reference.AttachmentId && item.FileId == reference.FileId);
            if (_lifetime.IsCancellationRequested || !IsOpen || !CanRead || found is null ||
                (!found.IsImage() && (!preview || !found.IsVideo())))
                throw new InvalidOperationException("The catalog image is no longer available.");
            return (found, Token, AccessRevision, _catalogAccess.Token);
        }

        var (file, accessToken, accessRevision, accessCancellation) = Dispatcher.UIThread.CheckAccess()
            ? CaptureAccess()
            : await Dispatcher.UIThread.InvokeAsync(CaptureAccess, DispatcherPriority.Default, cancellationToken);
        if (!preview && file.Size > AttachmentImageInfo.MaximumOriginalBytes)
            throw new InvalidDataException("The original exceeds the image viewer limit.");
        using var linked =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token, accessCancellation);
        if (_api is not IImageFileApi api) throw new InvalidOperationException("Image access is unavailable.");
        var key = new ImageFileKey(Address, _context.InstanceId, _context.UserId, file.FileId, preview);
        var image = await ClientCache.Shared.ReadImageAsync(key, api, accessToken, file.CatalogFileId, false,
            preview ? FilePreviewLimits.MaximumAnimationBytes : file.Size, linked.Token, size).ConfigureAwait(false);

        Task ValidateAsync(CancellationToken token)
        {
            if (!Dispatcher.UIThread.CheckAccess())
                return Dispatcher.UIThread.InvokeAsync(Validate, DispatcherPriority.Default, token).GetTask();

            Validate();
            return Task.CompletedTask;

            void Validate()
            {
                token.ThrowIfCancellationRequested();
                if (!CanReadCatalogFile(file, accessRevision) || Token != accessToken)
                    throw new OperationCanceledException(token);
            }
        }

        try
        {
            await ValidateAsync(linked.Token).ConfigureAwait(false);
            image.FenceRefresh(ValidateAsync, _lifetime.Token, accessCancellation);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private async Task ReadCatalogDownloadAsync(CatalogFileDto file, Stream destination,
        CancellationToken cancellationToken, IProgress<long>? progress)
    {
        var token = await Dispatcher.UIThread.InvokeAsync(
            () => !CanRead || _lifetime.IsCancellationRequested
                ? throw new OperationCanceledException(cancellationToken)
                : Token,
            DispatcherPriority.Default, cancellationToken);
        await using var counted = new FileReadCounterStream(destination);
        await _api.ReadFileAsync(Address, token, file.CatalogFileId, false, false, counted,
            Math.Max(1, file.Size), progress, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (counted.WrittenBytes != file.Size)
            throw new InvalidDataException("The original download is incomplete.");
    }

    public async Task<string> SaveDownloadAsync(CatalogFileDto file, DownloadFileSaver saver,
        CancellationToken cancellationToken = default)
    {
        var (row, revision) = Dispatcher.UIThread.CheckAccess()
            ? StartDownload()
            : await Dispatcher.UIThread.InvokeAsync(StartDownload, DispatcherPriority.Default, cancellationToken);
        await row.Operation.WaitAsync();
        var path = row.Operation.SavedPath ??
                   throw row.Operation.Failure ?? new OperationCanceledException(cancellationToken);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (AccessRevision == revision) ErrorText = string.Empty;
        });

        return path;

        (FileDownloadItem Row, long Revision) StartDownload()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!CanReadCatalogFile(file, AccessRevision))
                throw new InvalidOperationException("The file is no longer available in this catalog.");
            // Navigation only retires preview access. Downloads survive it and remain tied to permissions.
            var startRevision = AccessRevision;
            var download = Downloads.StartCatalogDownload(file,
                (progress, writeToken) => saver.SaveAsync(file.DisplayName,
                    (stream, readToken) => ReadCatalogDownloadAsync(file, stream, readToken, progress), writeToken),
                cancellationToken);
            return (download, startRevision);
        }
    }
}
