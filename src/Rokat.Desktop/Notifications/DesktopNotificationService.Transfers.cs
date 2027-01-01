using System.ComponentModel;
using System.Runtime.CompilerServices;
using Rokat.Desktop.Infrastructure.Presentation;
using Avalonia.Threading;
using Lucide.Avalonia;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.ViewModels.Files;

namespace Rokat.Desktop.Notifications;

/// <summary>Combines active server file transfers into one background card and reports each successful save or publication.</summary>
internal sealed partial class DesktopNotificationService
{
    private readonly Dictionary<INotifyPropertyChanged, CatalogTransfer> _transfers = [];
    private VisibleNotification? _transferProgress;
    private readonly ConditionalWeakTable<object, object> _reportedTransferEvents = new();
    private bool _windowInBackground;
    private bool _transferProgressDismissed;
    private bool _transferRefreshScheduled;

    internal void SetWindowInBackground(bool background)
    {
        if (_windowInBackground == background) return;
        _windowInBackground = background;
        RefreshTransferProgress();
    }

    internal void TrackCatalog(FileCatalogViewModel catalog, TextContextKey context, string serverName)
    {
        var lifetime = catalog.Lifetime;
        // The catalog owns its rows across panel visits. The visible download list can reset and
        // re-add the same rows, so subscribe at creation, before even a very short download starts.
        catalog.Downloads.DownloadAdded += StartTracking;
        catalog.Downloads.DownloadRemoved += StopTracking;
        foreach (var row in catalog.Uploads.Transfers) StartTracking(row);
        catalog.Uploads.Transfers.CollectionChanged += (_, change) =>
        {
            if (change.OldItems is not null)
                foreach (FileUploadRow row in change.OldItems) StopTracking(row);

            if (change.NewItems is null) return;

            foreach (FileUploadRow row in change.NewItems)
                if (!row.IsPublished) StartTracking(row);
        };
        catalog.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(catalog.CanRead) && !catalog.CanRead) ClearTransfers();
        };
        lifetime.Register(() => Dispatcher.UIThread.Post(ClearTransfers));

        return;

        void StartTracking(INotifyPropertyChanged row)
        {
            if (row is FileUploadRow upload) upload.UsesDesktopNotifications = true;
            if (row is FileDownloadItem download) download.UsesDesktopNotifications = true;
            row.PropertyChanged += OnTransferChanged;
            OnTransferChanged(row, new PropertyChangedEventArgs(string.Empty));
        }

        void StopTracking(INotifyPropertyChanged row)
        {
            row.PropertyChanged -= OnTransferChanged;
            // Free the pinned slot before showing the result, even if a job finished between UI updates.
            if (_transfers.Remove(row) || _transfers.Count == 0) RefreshTransferProgress();
        }

        void ClearTransfers()
        {
            if (_disposed) return;
            foreach (var pair in _transfers.Where(pair => pair.Value.Lifetime == lifetime).ToArray())
                _transfers.Remove(pair.Key);
            foreach (var entry in _visible.Where(entry => entry.Window.IsFileTransfer && entry.Token == lifetime &&
                         entry != _transferProgress).ToArray())
                Remove(entry);
            RefreshTransferProgress();
        }

        void OnTransferChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (_disposed || lifetime.IsCancellationRequested || !catalog.CanRead ||
                sender is not INotifyPropertyChanged row) return;
            switch (row)
            {
                case FileDownloadItem { IsCompleted: true } download:
                    StopTracking(row);
                    ReportResult(download.StateText, Path.GetFileName(download.Operation.SavedPath) ?? download.FileName,
                        download, context, lifetime, isError: false);
                    return;
                case FileUploadRow { ShowResult: true, HasResultNotification: true } upload:
                    StopTracking(row);
                    ReportResult(upload.IsPublished ? TextValue.Resource("UiUploadCompleted") : upload.StateText,
                        upload.Name, upload.StatusEventKey, context, lifetime, isError: false);
                    return;
                case FileDownloadItem { IsErrorVisible: true } download:
                    _transfers.Remove(row);
                    ReportResult(download.StateText, download.FileName, download.StatusEventKey, context, lifetime, isError: true);
                    break;
                case FileUploadRow { IsErrorVisible: true } upload:
                    _transfers.Remove(row);
                    ReportResult(upload.ErrorText, upload.Name, upload.ErrorEventKey, context, lifetime, isError: true);
                    break;
                case FileDownloadItem { Operation.State: FileDownloadState.Downloading } download:
                    _transfers[row] = new CatalogTransfer(context, serverName, download.FileName, false,
                        download.Operation.ReceivedBytes, download.Operation.Size, lifetime);
                    break;
                case FileUploadRow { IsActiveTransfer: true } upload:
                    _transfers[row] = new CatalogTransfer(context, serverName, upload.Name, true,
                        upload.Transfer.TransferredBytes, upload.Transfer.Size, lifetime, upload.IsPublishing);
                    break;
                default:
                    _transfers.Remove(row);
                    break;
            }

            // Validation and publication can each change several properties in one dispatcher turn.
            if (_transferRefreshScheduled) return;
            _transferRefreshScheduled = true;
            Dispatcher.UIThread.Post(() =>
            {
                _transferRefreshScheduled = false;
                RefreshTransferProgress();
            });
        }
    }

    private void ReportResult(TextValue title, string fileName, object eventKey, TextContextKey context,
        CancellationToken lifetime, bool isError)
    {
        // Record each attempt before presentation (including suppressed events), never by localized text.
        if (_reportedTransferEvents.TryGetValue(eventKey, out _)) return;
        _reportedTransferEvents.Add(eventKey, new object());
        ShowOperationStatus(LocalizationService.Current.Render(title), _settings.ShowMessageText ? fileName : null, isError,
            StatusCategory.Ordinary, eventKey, context, lifetime);
    }

    private void RefreshTransferProgress()
    {
        if (_disposed) return;
        if (_transfers.Count == 0) _transferProgressDismissed = false;
        if (!_windowInBackground || _transferProgressDismissed || _transfers.Count == 0 ||
            IsSuppressed(_displayGeneration) || _screens?.Primary is not { } screen)
        {
            if (_transferProgress is { } current) Remove(current);
            return;
        }

        var first = _transfers.Values.First();
        var single = _transfers.Count == 1;
        var progress = 100 * _transfers.Values.Sum(item => (double)item.Bytes) /
            _transfers.Values.Sum(item => (double)item.Size);
        var title = single ? first.ProgressTitle(progress)
            : string.Format(Strings.Culture, Strings.Get("CatalogTransferProgress"), _transfers.Count, progress);
        var context = single ? first.ServerName : Strings.Get("UiSharedFiles");
        var name = single ? first.Name : string.Empty;
        var icon = !single ? LucideIconKind.FolderOpen : first.Upload ? LucideIconKind.Upload : LucideIconKind.Download;
        if (_transferProgress is { } existing)
        {
            existing.Window.UpdateTransferProgress(title, context, name, _settings.ShowMessageText, icon, progress);
            return;
        }

        var window = NotificationToastWindow.FileTransfer(title, context, name, _settings.ShowMessageText, icon, progress);
        // One card can cover several sessions. Retire only the affected rows when one of them closes.
        _transferProgress = new VisibleNotification(window, _delivery.Capture(first.Context, Guid.Empty), null,
            CancellationToken.None, survivesContextClose: true);
        PresentWindow(_transferProgress, screen);
    }

    /// <summary>Describes the current byte count and server-side stage of one active transfer.</summary>
    private readonly record struct CatalogTransfer(TextContextKey Context,
        string ServerName, string Name, bool Upload, long Bytes, long Size, CancellationToken Lifetime, bool Publishing = false)
    {
        public string ProgressTitle(double progress)
        {
            if (Publishing) return Strings.Get("UiCatalogUploadPublishing");
            if (Upload && Bytes == Size) return Strings.Get("CatalogTransferChecking");
            return string.Format(Strings.Culture, Strings.Get(Upload ? "UiUploadingFiles" : "UiDownloading"), progress);
        }
    }
}
