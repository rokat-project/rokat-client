using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Collections;
using Rokat.Desktop.Infrastructure.Files;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Services.Preferences;
using Serilog;

namespace Rokat.Desktop.ViewModels.Files;

internal enum CatalogRead
{
    Open,
    Refresh,
    Navigation,
    Publication,
    Edit
}

/// <summary>Presents shared server files, catalog editing and resumable uploads.</summary>
public sealed partial class FileCatalogViewModel : ObservableObject, IAsyncDisposable
{
    private readonly IFileApi _api;
    private readonly ServerContext _context;
    private readonly CancellationTokenSource _lifetime;
    private readonly CatalogFolderTree _tree = new();
    private ChannelPermission _permissions;
    private ChannelPermission? _everyonePermissions;

    private long _folderRevision;
    private object? _navigation;
    private CancellationTokenSource? _catalogLoad;

    [NotifyCanExecuteChangedFor(nameof(CreateFolderCommand))]
    [ObservableProperty] public partial bool IsOpen { get; set; }

    [NotifyCanExecuteChangedFor(nameof(RefreshCommand), nameof(UpCommand), nameof(OpenFolderCommand),
        nameof(PreviewCommand), nameof(BreadcrumbCommand), nameof(DownloadFileCommand), nameof(CreateFolderCommand),
        nameof(PrimaryActionCommand))]
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty), nameof(ShowSearchCount), nameof(ShowNoSearchMatches))]
    public partial bool Busy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial TextValue ErrorText { get; set; } = string.Empty;

    [ObservableProperty] public partial FileFolderDto? SelectedFolder { get; set; }
    [ObservableProperty] public partial CatalogFileDto? SelectedFile { get; set; }

    [ObservableProperty]
    public partial CatalogTileItem? SelectedItem { get; set; }

    [ObservableProperty] public partial bool IsCardsView { get; set; }

    public FileCatalogViewModel(ServerContext context, IFileApi api)
        : this(context, api, CancellationToken.None)
    {
    }

    internal FileCatalogViewModel(ServerContext context, IFileApi api, CancellationToken session)
        : this(context, api, CatalogUploadCheckpoints.PathFor(context), session)
    {
    }

    internal FileCatalogViewModel(ServerContext context, IFileApi api, string transferPath,
        CancellationToken session = default)
    {
        _api = api;
        _context = context;
        Token = context.SessionToken ?? throw new InvalidOperationException("A connected session is required.");
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(session);
        ReadImage = ReadCatalogImageAsync;
        ReadAudio = ReadCatalogAudioAsync;
        _tree.ShowPath(CurrentFolderId);
        Items.CollectionChanged += (_, _) => RefreshVisibleItems(Search);
        Downloads = new FileDownloadsViewModel(_lifetime.Token);
        Uploads = new CatalogUploadsViewModel(context, api, transferPath, ShowError, value => ErrorText = value,
            folder => IsOpen && CanRead && CurrentFolderId == folder
                ? LoadCatalogAsync(++_folderRevision, folder, CatalogRead.Publication)
                : Task.CompletedTask);
        Uploads.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CatalogUploadsViewModel.RowCount)) OnPropertyChanged(nameof(TransferCount));
        };
        Downloads.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FileDownloadsViewModel.RowCount)) OnPropertyChanged(nameof(TransferCount));
        };
    }

    private Uri Address => _context.ServerAddress;
    internal CancellationToken Lifetime => _lifetime.Token;
    private string Token { get; set; }
    public ObservableCollection<FileFolderDto> Folders { get; } = [];
    public ObservableCollection<CatalogFileDto> Files { get; } = [];
    public ObservableCollection<CatalogDestination> Destinations => _tree.Destinations;
    public CatalogUploadsViewModel Uploads { get; }
    public FileDownloadsViewModel Downloads { get; }
    public BatchObservableCollection<CatalogTileItem> Items { get; } = [];
    public BatchObservableCollection<CatalogBreadcrumb> Breadcrumbs => _tree.Breadcrumbs;
    public int TransferCount => Uploads.RowCount + Downloads.RowCount;
    internal CatalogRead LastRead { get; private set; }

    [RelayCommand(CanExecute = nameof(CanRead), AllowConcurrentExecutions = true)]
    private async Task OpenAsync()
    {
        IsOpen = true;
        await RunAsync(() => RefreshAsync(CatalogRead.Open));
    }

    [RelayCommand]
    private void Close()
    {
        IsOpen = false;
    }

    [RelayCommand]
    private void ShowList()
    {
        IsCardsView = false;
    }

    [RelayCommand]
    private void ShowCards()
    {
        IsCardsView = true;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteRefresh), AllowConcurrentExecutions = true)]
    private Task Refresh()
    {
        return RunAsync(() => RefreshAsync(CatalogRead.Refresh));
    }

    private bool CanExecuteRefresh()
    {
        return !Busy && CanRead;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteUp), AllowConcurrentExecutions = true)]
    private Task UpAsync()
    {
        return NavigateAsync(_tree.ParentOf(CurrentFolderId));
    }

    private bool CanExecuteUp()
    {
        return !Busy && CanRead && CurrentFolderId is not null;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteOpenFolder), AllowConcurrentExecutions = true)]
    private Task OpenFolderAsync()
    {
        return SelectedFolder is { } folder ? NavigateAsync(folder.FolderId) : Task.CompletedTask;
    }

    private bool CanExecuteOpenFolder()
    {
        return !Busy && CanRead && SelectedFolder is not null;
    }

    [RelayCommand(CanExecute = nameof(CanExecutePreview))]
    private void Preview()
    {
        if (SelectedFile is { } file) PreviewRequested?.Invoke(this, file);
    }

    private bool CanExecutePreview()
    {
        return !Busy && SelectedFile is { } file && CanRead &&
               (file.IsImage() || file.IsVideo() || file.IsAudio() || file.HasContent());
    }

    [RelayCommand]
    private void ActivateSelection()
    {
        if (SelectedFolder is not null && OpenFolderCommand.CanExecute(null))
            OpenFolderCommand.Execute(null);
        else if (PreviewCommand.CanExecute(null)) PreviewCommand.Execute(null);
    }

    [RelayCommand(CanExecute = nameof(CanExecutePrimaryAction), AllowConcurrentExecutions = true)]
    private async Task PrimaryActionAsync(CatalogTileItem? item)
    {
        if (item is null || !CanExecutePrimaryAction(item)) return;
        SelectedItem = item;
        if (item.IsFolder)
            await OpenFolderAsync();
        else if (item.CanPreview)
            Preview();
        else
            await DownloadFileAsync(item);
    }

    private bool CanExecutePrimaryAction(CatalogTileItem? item) =>
        !Busy && CanRead && item is not null && Items.Contains(item) &&
        (item.IsFolder || item.CanPreview || CanDownloadFile(item));

    [RelayCommand(CanExecute = nameof(CanExecuteBreadcrumb), AllowConcurrentExecutions = true)]
    private Task BreadcrumbAsync(CatalogBreadcrumb? crumb)
    {
        return crumb is not null && Breadcrumbs.Contains(crumb)
            ? NavigateAsync(crumb.Id)
            : Task.CompletedTask;
    }

    private bool CanExecuteBreadcrumb(CatalogBreadcrumb? crumb)
    {
        return !Busy && CanRead && crumb is { IsCurrent: false };
    }

    public event EventHandler<CatalogFileDto>? PreviewRequested;
    public bool CanRead => _permissions.HasFlag(ChannelPermission.UseFileStorage);
    public bool CanUpload => Uploads.CanUpload;
    public bool CanCreateFolder => CanRead && _permissions.HasFlag(ChannelPermission.ManageFileStorage);

    public bool CanEditSelection => CanRead && _permissions.HasFlag(ChannelPermission.ManageFileStorage) &&
                                    (SelectedFile is not null || SelectedFolder is not null);

    public bool IsFileManagementActionElevated =>
        _everyonePermissions?.HasFlag(ChannelPermission.UseFileStorage | ChannelPermission.ManageFileStorage) != true;

    public bool IsEmpty => !Busy && Folders.Count == 0 && Files.Count == 0 && TextValue.IsEmpty(ErrorText);

    public TextValue LocationText => _tree.Location(CurrentFolderId);

    public void UpdateAccessToken(string token)
    {
        Token = token;
        Uploads.UpdateAccessToken(token);
    }

    public void SetPermissions(ChannelPermission permissions, ChannelPermission? everyonePermissions = null)
    {
        var wasFileManagementElevated = IsFileManagementActionElevated;
        _everyonePermissions = everyonePermissions;
        if (wasFileManagementElevated != IsFileManagementActionElevated)
            OnPropertyChanged(nameof(IsFileManagementActionElevated));
        if (_permissions == permissions) return;

        var couldRead = CanRead;
        var couldUpload = CanUpload;
        var couldCreateFolder = CanCreateFolder;
        var wasEmpty = IsEmpty;
        _permissions = permissions;
        Uploads.SetAccess(CanRead);
        if (!CanRead)
        {
            ++_folderRevision;
            ResetCatalog();
            ErrorText = string.Empty;
        }

        if (couldRead != CanRead) OnPropertyChanged(nameof(CanRead));
        if (couldUpload != CanUpload) OnPropertyChanged(nameof(CanUpload));
        if (couldCreateFolder != CanCreateFolder) OnPropertyChanged(nameof(CanCreateFolder));
        if (wasEmpty != IsEmpty) OnPropertyChanged(nameof(IsEmpty));
        UpdateCommands();
    }

    private Task RefreshAsync(CatalogRead reason)
    {
        var revision = ++_folderRevision;
        var folder = CurrentFolderId;
        InvalidateCatalogAccess();
        if (CanUpload) _ = Uploads.RefreshPolicyAsync(_catalogAccess.Token);
        return LoadCatalogAsync(revision, folder, reason);
    }

    private async Task LoadCatalogAsync(long revision, Guid? folder, CatalogRead reason)
    {
        LastRead = reason;
        // A publication replaces the folder listing without revoking access to unrelated downloads.
        using var load = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, _catalogAccess.Token);
        var previous = _catalogLoad;
        _catalogLoad = load;
        try
        {
            previous?.Cancel();
            await LoadCatalogSnapshotAsync(revision, folder, load.Token);
            if (reason != CatalogRead.Publication && !load.IsCancellationRequested && revision == _folderRevision && CanRead)
                await Uploads.ValidateRestoredTransfersAsync();
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (load.IsCancellationRequested &&
                                          exception is AppApiException or HttpRequestException or IOException)
        {
            // A late response or transport error from a retired catalog cannot affect the current screen.
        }
        finally
        {
            if (ReferenceEquals(_catalogLoad, load)) _catalogLoad = null;
        }
    }

    private async Task<(IReadOnlyList<FileFolderDto> Folders, IReadOnlyCollection<CatalogFileDto> Files)>
        ReadFolderAsync(Guid? folder, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var page = await _api.GetCatalogAsync(Address, Token, folder, cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!page.HasMore) return (page.Folders, page.Files);

            var folders = page.Folders;
            var publications = page.Files.ToDictionary(file => file.CatalogFileId);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            while (page.HasMore)
            {
                var cursor = page.NextCursor;
                if (string.IsNullOrEmpty(cursor) || !cursors.Add(cursor))
                    throw new AppApiException(AppApiError.InvalidResponse);

                // Re-read the boundary row. A shifted offset could otherwise skip a live download.
                CatalogFileDto? boundary = null;
                if (page.Files.Count > 1 && int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture,
                        out var offset) && offset > 1)
                {
                    boundary = page.Files[^1];
                    cursor = (offset - 1).ToString(CultureInfo.InvariantCulture);
                }

                page = await _api.GetCatalogAsync(Address, Token, folder, cursor, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (boundary is not null && page.Files.FirstOrDefault() != boundary) break;
                foreach (var file in page.Files)
                {
                    if (!publications.TryGetValue(file.CatalogFileId, out var saved) || file.Version > saved.Version)
                        publications[file.CatalogFileId] = file;
                }

                if (!page.HasMore) return (folders, publications.Values);
            }
        }

        throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.Conflict);
    }

    private async Task LoadCatalogSnapshotAsync(long revision, Guid? folder, CancellationToken cancellationToken)
    {
        if (!IsCurrent()) return;
        var previousFile = SelectedFile;
        var previousFolder = SelectedFolder;
        var (folders, files) = await ReadFolderAsync(folder, cancellationToken);
        if (!IsCurrent()) return;
        var all = await _api.GetFoldersAsync(Address, Token, cancellationToken);
        if (!IsCurrent()) return;
        if (!Folders.SequenceEqual(folders))
        {
            Folders.Clear();
            foreach (var item in folders) Folders.Add(item);
        }
        if (!Files.SequenceEqual(files))
        {
            Files.Clear();
            foreach (var item in files) Files.Add(item);
        }
        // Renaming changes the publication version without changing the file being downloaded.
        // Only a complete snapshot of the original folder can invalidate an in-flight publication.
        Downloads.CancelCatalogDownloads(source => source.FolderId == folder &&
            !Files.Any(item => item.CatalogFileId == source.CatalogFileId && item.FileId == source.FileId));
        // Keep the view objects of unchanged publications. Comparing the full records also
        // invalidates changed metadata even when the file itself is shared by several entries.
        var oldFolders = new Dictionary<FileFolderDto, CatalogTileItem>();
        var oldFiles = new Dictionary<CatalogFileDto, CatalogTileItem>();
        foreach (var tile in Items)
        {
            if (tile.Folder is { } oldFolder) oldFolders[oldFolder] = tile;
            if (tile.File is { } oldFile) oldFiles[oldFile] = tile;
        }
        List<CatalogTileItem> tiles =
        [
            with(Folders.Count + Files.Count),
            .. Folders.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(item => oldFolders.GetValueOrDefault(item) ?? new CatalogTileItem(item)),
            .. Files.OrderBy(item => item.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(item => oldFiles.GetValueOrDefault(item) ?? new CatalogTileItem(item))
        ];
        if (!Items.SequenceEqual(tiles)) Items.ReplaceWith(tiles);
        _tree.Replace(all, folders, CurrentFolderId);
        SelectedItem = VisibleItems.FirstOrDefault(item =>
            previousFile is not null
                ? item.File?.CatalogFileId == previousFile.CatalogFileId
                : previousFolder is not null && item.Folder?.FolderId == previousFolder.FolderId);
        OnPropertyChanged(nameof(LocationText));
        OnPropertyChanged(nameof(IsEmpty));
        UpdateCommands();
        return;

        bool IsCurrent()
        {
            return !cancellationToken.IsCancellationRequested && revision == _folderRevision && CanRead;
        }
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (Busy || _lifetime.IsCancellationRequested) return;
        var navigation = _navigation = new object();
        Busy = true;
        ErrorText = "";
        try
        {
            await action();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (ReferenceEquals(_navigation, navigation)) ShowError(exception);
        }
        finally
        {
            if (ReferenceEquals(_navigation, navigation)) EndNavigation();
        }
    }

    private void EndNavigation()
    {
        if (_navigation is null) return;
        _navigation = null;
        Busy = false;
    }

    public void ShowError(Exception exception)
    {
        if (exception is not InvalidDataException and not ArgumentException)
            Log.Logger.WriteSafeFailure(exception, "FileCatalogOperation",
                instanceId: _context.InstanceId);
        ErrorText = DescribeError(exception);
    }

    [RelayCommand]
    private void DismissError() => ErrorText = string.Empty;

    private static TextValue DescribeError(Exception exception)
    {
        return FileTransferErrorText.Describe(exception) ??
               TextValue.Resource(exception switch
               {
                   AppApiException
                   {
                       ServerCode: ApiErrorCodes.Conflict
                   } => "UiTheItemChangedRefreshBeforeRetrying",
                   AppApiException
                   {
                       ServerCode: ApiErrorCodes.FolderNotEmpty
                   } => "UiOnlyEmptyFoldersCanBeDeleted",
                   _ =>
                       "UiTheOperationFailedCheckTheConnectionAndFileAvailability"
               });
    }

    private void UpdateCommands()
    {
        OnPropertyChanged(nameof(CanEditSelection));
        foreach (var command in new[]
                 {
                     OpenCommand, RefreshCommand, UpCommand, OpenFolderCommand, PreviewCommand, BreadcrumbCommand,
                     DownloadFileCommand, CreateFolderCommand, PrimaryActionCommand
                 }) command.NotifyCanExecuteChanged();
    }

    partial void OnSelectedFileChanged(CatalogFileDto? value)
    {
        if (value is not null) SelectedFolder = null;

        SynchronizeTileSelection();
        UpdateCommands();
    }

    partial void OnSelectedFolderChanged(FileFolderDto? value)
    {
        if (value is not null) SelectedFile = null;

        SynchronizeTileSelection();
        UpdateCommands();
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync();
        InvalidateCatalogAccess();
        await Downloads.DisposeAsync();
        await Uploads.DisposeAsync();
        _catalogAccess.Dispose();
        _lifetime.Dispose();
    }
}
