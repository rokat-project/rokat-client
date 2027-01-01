using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Core.Files;

namespace Rokat.Desktop.ViewModels.Files;

/// <summary>Owns one server/profile's download jobs and exposes only the selected permitted channel's progress.</summary>
public sealed partial class FileDownloadsViewModel : ObservableObject, IAsyncDisposable
{
    private readonly CancellationToken _lifetime;
    private readonly List<Models.Files.FileDownloadItem> _all = [];
    private Guid? _channel;
    private bool _allowed = true;

    public FileDownloadsViewModel(CancellationToken lifetime)
    {
        _lifetime = lifetime;
        Items.CollectionChanged += (_, _) => UpdateRowCount();
    }

    public ObservableCollection<Models.Files.FileDownloadItem> Items { get; } = [];
    internal bool HasActiveDownloads => _all.Any(item => item.Operation.State is FileDownloadState.Queued or FileDownloadState.Downloading);
    [ObservableProperty] public partial int RowCount { get; private set; }

    private void UpdateRowCount() => RowCount = Items.Count(item => item.IsActive || item.CanRetry);

    internal event Action<Models.Files.FileDownloadItem>? DownloadAdded;
    internal event Action<Models.Files.FileDownloadItem>? DownloadRemoved;

    public Models.Files.FileDownloadItem Start(string name, long size, Func<IProgress<long>, CancellationToken, Task<string>> save,
        Guid? channelId = null, CancellationToken request = default) =>
        Start(new FileDownloadOperation(name, size, save), channelId, null, request);

    internal Models.Files.FileDownloadItem StartCatalogDownload(CatalogFileDto file,
        Func<IProgress<long>, CancellationToken, Task<string>> save, CancellationToken request) =>
        Start(new FileDownloadOperation(file.DisplayName, file.Size, save), null, file, request);

    internal Models.Files.FileDownloadItem StartBotDownload(Guid resultId, FileAttachmentDto attachment,
        Func<IProgress<long>, CancellationToken, Task<string>> save, Guid? channelId, CancellationToken request) =>
        Start(new FileDownloadOperation(attachment.FileName, attachment.Size, save), channelId, null, request,
            (resultId, attachment));

    private Models.Files.FileDownloadItem Start(FileDownloadOperation operation, Guid? channelId,
        CatalogFileDto? catalogFile, CancellationToken request,
        (Guid ResultId, FileAttachmentDto Attachment)? botSource = null)
    {
        var row = new Models.Files.FileDownloadItem(operation, channelId, _lifetime, request)
        {
            CatalogFile = catalogFile,
            BotSource = botSource
        };
        row.StateChanged += Refresh;
        row.Dismissed += Remove;
        _all.Add(row);
        Refresh();
        DownloadAdded?.Invoke(row);
        _ = row.StartAsync();
        return row;
    }

    public void SelectScope(Guid? channelId, bool allowed)
    {
        _channel = channelId;
        _allowed = allowed;
        Refresh();
    }

    public void CancelScope(Guid channelId)
    {
        foreach (var row in _all
                     .Where(row => row.ChannelId == channelId && row.Operation.State != FileDownloadState.Completed)
                     .ToArray())
            _ = row.Operation.CancelAsync();
    }

    internal void CancelCatalogDownloads(Func<CatalogFileDto, bool>? unavailable = null)
    {
        // An old grant must not authorize retries, even for failed rows hidden from the current view.
        foreach (var row in _all)
            if (row.CatalogFile is { } file && (unavailable is null || unavailable(file)))
                _ = row.Operation.CancelAsync();
    }

    internal void CancelUnavailableBotDownloads(Func<Guid, FileAttachmentDto, bool> isAvailable)
    {
        // Private results may disappear while a transfer is active or while a failed row offers retry.
        foreach (var row in _all)
            if (!row.IsCompleted && row.BotSource is { } source && !isAvailable(source.ResultId, source.Attachment))
                _ = row.Operation.CancelAsync();
    }

    private void Refresh()
    {
        foreach (var row in _all.Where(row => row.Operation.State == FileDownloadState.Cancelled).ToArray())
            Remove(row);
        var visible = _all.Where(row => _allowed && row.ChannelId == _channel).ToArray();
        UpdateRowCount();
        if (visible.SequenceEqual(Items)) return;
        Items.Clear();
        foreach (var row in visible) Items.Add(row);
    }

    private void Remove(Models.Files.FileDownloadItem row)
    {
        row.StateChanged -= Refresh;
        row.Dismissed -= Remove;
        row.Detach();
        _all.Remove(row);
        Items.Remove(row);
        DownloadRemoved?.Invoke(row);
    }

    public async ValueTask DisposeAsync()
    {
        var rows = _all.ToArray();
        foreach (var row in rows) row.Detach();
        await Task.WhenAll(rows.Select(row => row.Operation.WaitAsync())).ConfigureAwait(false);
    }
}
