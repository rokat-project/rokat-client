using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Services.Preferences;
using Serilog;

namespace Rokat.Desktop.ViewModels.Files;

/// <summary>Owns resumable catalog uploads and their checkpoints independently of the catalog panel.</summary>
public sealed partial class CatalogUploadsViewModel : ObservableObject, IAsyncDisposable
{
    private const int MaximumPendingUploads = 100;
    private readonly IFileApi _api;
    private readonly Guid _instanceId;
    private readonly FileTransferCoordinator _transfers;
    private readonly CatalogUploadCheckpoints _checkpoints;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _uploadAccess;
    private readonly HashSet<Task> _work = [];
    private TaskCompletionSource? _capacityChanged;
    private readonly Dictionary<object, int> _deferredSelections = [];

    private static TaskCompletionSource NewCapacitySignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void SignalCapacityChanged()
    {
        var previous = _capacityChanged;
        _capacityChanged = null;
        previous?.TrySetResult();
    }
    private readonly Action<Exception> _reportError;
    private readonly Action<TextValue> _setStatus;
    private readonly Func<Guid?, Task> _refreshPublishedFolder;

    internal CatalogUploadsViewModel(ServerContext context, IFileApi api, string transferPath,
        Action<Exception> reportError, Action<TextValue> setStatus, Func<Guid?, Task> refreshPublishedFolder)
    {
        _api = api;
        _instanceId = context.InstanceId;
        Address = context.ServerAddress;
        Token = context.SessionToken ?? throw new InvalidOperationException("A connected session is required.");
        _transfers = new FileTransferCoordinator(api, Address, FileUploadScope.Catalog, Token);
        _checkpoints = new CatalogUploadCheckpoints(transferPath);
        _reportError = reportError;
        _setStatus = setStatus;
        _refreshPublishedFolder = refreshPublishedFolder;
        Transfers.CollectionChanged += (_, _) => RefreshRowCount();
        RestoreTransfers();
    }

    private Uri Address { get; }
    private string Token { get; set; }
    public ObservableCollection<Models.Files.FileUploadRow> Transfers { get; } = [];
    [ObservableProperty] public partial int RowCount { get; private set; }

    internal void RefreshRowCount()
    {
        RowCount = Transfers.Count(row => row.ShowTransferDetails);
        SignalCapacityChanged();
    }

    public int DeferredUploadCount { get; private set; }
    public bool HasDeferredUploads => DeferredUploadCount > 0;
    public TextValue DeferredUploadsText => TextValue.Resource("UiCatalogUploadsWaitingForSpace", DeferredUploadCount);

    private void SetDeferredCount(object selection, int count)
    {
        if (_deferredSelections.GetValueOrDefault(selection) == count) return;
        if (count == 0) _deferredSelections.Remove(selection);
        else _deferredSelections[selection] = count;
        UpdateDeferredCount();
    }

    private void UpdateDeferredCount()
    {
        var count = _deferredSelections.Values.Sum();
        if (DeferredUploadCount == count) return;
        DeferredUploadCount = count;
        OnPropertyChanged(nameof(DeferredUploadCount));
        OnPropertyChanged(nameof(HasDeferredUploads));
        OnPropertyChanged(nameof(DeferredUploadsText));
    }

    private void ClearDeferredSelections()
    {
        if (_deferredSelections.Count == 0) return;
        _deferredSelections.Clear();
        UpdateDeferredCount();
    }

    public bool CanUpload { get; private set; }
    public long? MaximumFileSizeBytes { get; private set; }
    public TextValue UploadHint => MaximumFileSizeBytes is { } maximum
        ? TextValue.Resource("UiUploadMaximumSize", AttachmentImageInfo.FormatSize(maximum))
        : TextValue.Resource("UiUpload");

    internal async Task RefreshPolicyAsync(CancellationToken cancellationToken)
    {
        try
        {
            var limits = await _transfers.RefreshPolicyAsync(cancellationToken);
            if (cancellationToken.IsCancellationRequested) return;
            SetMaximumFileSize(limits.MaxFileSizeBytes);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Log.Logger.WriteSafeFailure(exception, "CatalogUploadPolicy", instanceId: _instanceId);
        }
    }

    private void SetMaximumFileSize(long maximum)
    {
        if (MaximumFileSizeBytes == maximum) return;
        MaximumFileSizeBytes = maximum;
        OnPropertyChanged(nameof(MaximumFileSizeBytes));
        OnPropertyChanged(nameof(UploadHint));
    }
    [ObservableProperty] public partial TextValue RecoveryWarningText { get; private set; } = string.Empty;

    [RelayCommand]
    private void DismissRecoveryWarning() => RecoveryWarningText = string.Empty;

    internal void UpdateAccessToken(string token)
    {
        Token = token;
        _transfers.UpdateAccessToken(token);
    }

    internal void SetAccess(bool allowed)
    {
        if (CanUpload == allowed) return;
        CanUpload = allowed;
        if (allowed) _uploadAccess = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        else
        {
            PauseWaitingUploads();
            ClearDeferredSelections();
            RetireAccess();
        }
        OnPropertyChanged(nameof(CanUpload));
        RefreshRows();
    }

    private void RetireAccess()
    {
        var access = _uploadAccess;
        _uploadAccess = null;
        access?.Cancel();
        access?.Dispose();
    }

    private void RefreshRows()
    {
        foreach (var row in Transfers) row.Refresh();
    }

    private async Task PublishAsync(Models.Files.FileUploadRow published)
    {
        if (_lifetime.IsCancellationRequested || !CanUpload || !Transfers.Contains(published) ||
            !published.CanBeginPublication || published.IsCancelling ||
            published.Transfer is not { State: FileTransferState.Completed, UploadId: { } id } ||
            _uploadAccess is not { } access) return;
        var token = access.Token;
        var completed = false;
        try
        {
            if (!await ValidateCompletedAsync(published, token) || token.IsCancellationRequested ||
                !Transfers.Contains(published)) return;
            published.PublicationState = FileUploadRow.PublicationStage.Publishing;
            published.Refresh();
            // Persist the original command and destination before any publication can reach the server.
            if (!SaveTransfers())
            {
                _setStatus(TextValue.Resource("UiCouldNotSaveUploadQueue"));
                return;
            }

            var request = new PublishCatalogFileRequest(published.Publication.RequestId, id,
                published.Publication.FolderId);
            try
            {
                await _api.PublishCatalogFileAsync(Address, Token, request, token);
            }
            catch (AppApiException exception) when (exception.ServerCode is ApiErrorCodes.FileNotFound
                                                        or ApiErrorCodes.FileUploadExpired
                                                        or ApiErrorCodes.FileSourceUnavailable)
            {
                published.PublicationState = FileUploadRow.PublicationStage.NeedsValidation;
                published.Failure = exception;
                throw;
            }

            if (token.IsCancellationRequested) return;
            published.PublicationState = FileUploadRow.PublicationStage.Published;
            published.Failure = null;
            completed = true;
            if (!SaveTransfers())
            {
                _setStatus(TextValue.Resource("UiCouldNotSaveUploadQueue"));
                return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!token.IsCancellationRequested && Transfers.Contains(published))
            {
                published.Failure = exception;
                Log.Logger.WriteSafeFailure(exception, "CatalogUploadOperation", instanceId: _instanceId);
            }
        }
        finally
        {
            if (published.IsPublishing)
                published.PublicationState = FileUploadRow.PublicationStage.Ready;
            published.Refresh();
            RefreshRows();
            if (completed) published.ScheduleDismiss();
        }

        if (!completed || !CanUpload) return;
        try
        {
            await _refreshPublishedFolder(published.Publication.FolderId);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!_lifetime.IsCancellationRequested) _reportError(exception);
        }
    }

    public Task UploadAsync(string path, Guid? folderId) => UploadFilesAsync([path], folderId);

    internal Task UploadFilesAsync(IReadOnlyList<string?> paths, Guid? folderId) =>
        Track(UploadFilesCoreAsync(paths, folderId));

    private async Task UploadFilesCoreAsync(IReadOnlyList<string?> paths, Guid? folderId)
    {
        if (!CanUpload || _uploadAccess is not { } access || paths.Count == 0) return;
        if (Transfers.Count(IsPending) >= MaximumPendingUploads)
        {
            _setStatus(TextValue.Resource("UiCatalogUploadQueueFull"));
            return;
        }
        var token = access.Token;
        FileTransferCoordinator.UploadBatch batch;
        try
        {
            batch = await _transfers.PrepareUploadsAsync(token);
            token.ThrowIfCancellationRequested();
            SetMaximumFileSize(batch.Limits.MaxFileSizeBytes);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            _reportError(exception);
            return;
        }

        if (!CanUpload || !ReferenceEquals(_uploadAccess, access) || token.IsCancellationRequested) return;
        UploadSelection selection;
        try
        {
            var selectedPaths = paths.ToArray();
            selection = await Task.Run(() => InspectSources(selectedPaths, batch.Limits.MaxFileSizeBytes, token), token);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            return;
        }
        if (!CanUpload || !ReferenceEquals(_uploadAccess, access) || token.IsCancellationRequested) return;

        ReportSelection(selection, batch.Limits.MaxFileSizeBytes);

        var next = 0;
        var selectionId = new object();
        var waiting = new Queue<FileUploadRow>();
        try
        {
            while (next < selection.Accepted.Count || waiting.Count > 0)
            {
                if (!CanUpload || !ReferenceEquals(_uploadAccess, access) || token.IsCancellationRequested) return;
                var available = MaximumPendingUploads - Transfers.Count(IsPending);
                var added = false;
                while (available-- > 0 && next < selection.Accepted.Count)
                {
                    var source = selection.Accepted[next++];
                    var row = new FileUploadRow(this, source.Path, source.Modified,
                        new FileTransferItem(Guid.NewGuid(), Guid.NewGuid(), source.Name, source.Size),
                        new CatalogUploadPublication(Guid.NewGuid(), folderId))
                    { IsWaitingInBatch = true };
                    Transfers.Add(row);
                    waiting.Enqueue(row);
                    added = true;
                }

                SetDeferredCount(selectionId, selection.Accepted.Count - next);

                // Persist the entire visible batch before the first network request.
                if (added && !SaveTransfers())
                {
                    PauseWaitingUploads(waiting);
                    _setStatus(TextValue.Resource("UiCouldNotSaveUploadQueue"));
                    return;
                }

                if (!waiting.TryDequeue(out var selected))
                {
                    await (_capacityChanged ??= NewCapacitySignal()).Task.WaitAsync(token);
                    continue;
                }

                if (!CanUpload || !ReferenceEquals(_uploadAccess, access) || token.IsCancellationRequested) return;
                if (!selected.IsWaitingInBatch || !Transfers.Contains(selected)) continue;
                selected.IsWaitingInBatch = false;
                await ResumeAsync(selected, batch);
                if (selected.Transfer.State == FileTransferState.Queued && !selected.IsRunning)
                {
                    PauseWaiting(selected);
                    PauseWaitingUploads(waiting);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Access ended while the selection was waiting for capacity.
        }
        finally
        {
            SetDeferredCount(selectionId, 0);
        }
    }

    private sealed record UploadSource(string Path, string Name, long Size, DateTime Modified);

    private sealed record UploadSelection(List<UploadSource> Accepted, int OversizedCount, string? OversizedName,
        long OversizedSize, int InvalidCount);

    private void ReportSelection(UploadSelection selection, long maximum)
    {
        var limit = AttachmentImageInfo.FormatSize(maximum);
        if (selection.OversizedCount > 0 && selection.InvalidCount > 0)
            _setStatus(TextValue.Resource("UiUploadMixedSelection", selection.OversizedCount, limit, selection.InvalidCount));
        else if (selection.OversizedCount > 1)
            _setStatus(TextValue.Resource("UiUploadFilesTooLarge", selection.OversizedCount, limit));
        else if (selection.OversizedCount == 1)
        {
            var size = AttachmentImageInfo.FormatSize(selection.OversizedSize);
            if (size == limit)
            {
                size = $"{selection.OversizedSize:N0} B";
                limit = $"{maximum:N0} B";
            }
            _setStatus(TextValue.Resource("UiUploadFileTooLarge", selection.OversizedName, size, limit));
        }
        else if (selection.InvalidCount > 0)
            _setStatus(TextValue.Resource("UiUploadInvalidSelection", selection.InvalidCount));
        else _setStatus(string.Empty);
    }

    private static UploadSelection InspectSources(IReadOnlyList<string?> paths, long maximum, CancellationToken token)
    {
        var accepted = new List<UploadSource>();
        var oversizedCount = 0;
        string? oversizedName = null;
        long oversizedSize = 0;
        var invalidCount = 0;
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path))
            {
                invalidCount++;
                continue;
            }
            try
            {
                var source = new FileInfo(path);
                var size = source.Length;
                if (size <= 0)
                {
                    invalidCount++;
                    continue;
                }
                if (size > maximum)
                {
                    oversizedCount++;
                    oversizedName = source.Name;
                    oversizedSize = size;
                }
                else accepted.Add(new UploadSource(source.FullName, source.Name, size, source.LastWriteTimeUtc));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                invalidCount++;
            }
        }
        token.ThrowIfCancellationRequested();
        return new UploadSelection(accepted, oversizedCount, oversizedName, oversizedSize, invalidCount);
    }

    private void PauseWaitingUploads() => PauseWaitingUploads(Transfers);

    private void PauseWaitingUploads(IEnumerable<FileUploadRow> rows)
    {
        var changed = false;
        foreach (var row in rows.Where(row => row.IsWaitingInBatch))
        {
            PauseWaiting(row);
            changed = true;
        }
        if (changed) SaveTransfers();
    }

    private static void PauseWaiting(FileUploadRow row)
    {
        row.IsWaitingInBatch = false;
        row.RequiresExplicitResume = true;
        row.Transfer = row.Transfer with { State = FileTransferState.Paused };
        row.Refresh();
    }

    internal void Pause(Models.Files.FileUploadRow row)
    {
        if (row.IsWaitingInBatch)
        {
            PauseWaiting(row);
            if (!SaveTransfers()) _setStatus(TextValue.Resource("UiCouldNotSaveUploadQueue"));
            return;
        }
        if (row.Cancellation is not { } cancellation) return;
        row.RequiresExplicitResume = true;
        cancellation.Cancel();
        if (!SaveTransfers()) _setStatus(TextValue.Resource("UiCouldNotSaveUploadQueue"));
    }

    internal Task ResumeAsync(Models.Files.FileUploadRow row, FileTransferCoordinator.UploadBatch? batch = null)
    {
        if (row.IsRunning || !row.CanBeginPublication || row.IsCancelling ||
            !Transfers.Contains(row) ||
            _lifetime.IsCancellationRequested || !CanUpload)
            return Task.CompletedTask;
        var paused = row.RequiresExplicitResume;
        if (row.IsWaitingInBatch) return Task.CompletedTask;
        row.RequiresExplicitResume = false;
        if (SaveTransfers())
            return Track(row.Transfer.State == FileTransferState.Completed ? PublishAsync(row) : TransferAsync(row, batch));

        row.RequiresExplicitResume = paused;
        _setStatus(TextValue.Resource("UiCouldNotSaveUploadQueue"));
        return Task.CompletedTask;
    }

    private Task Track(Task task)
    {
        _work.Add(task);
        _ = RetireAsync(task);
        return task;
    }

    private async Task RetireAsync(Task task)
    {
        try
        {
            await task;
        }
        finally
        {
            _work.Remove(task);
        }
    }

    private async Task TransferAsync(Models.Files.FileUploadRow row, FileTransferCoordinator.UploadBatch? batch)
    {
        if (_uploadAccess is not { } access) return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(access.Token);
        var token = cancellation.Token;
        row.Cancellation = cancellation;
        row.IsRunning = true;
        row.Failure = null;
        try
        {
            var progress = new UploadProgress(value =>
            {
                if (token.IsCancellationRequested || !ReferenceEquals(row.Cancellation, cancellation) ||
                    !Transfers.Contains(row)) return;
                if (row.IsPublished || (row.Transfer.State == FileTransferState.Completed &&
                                        value.State != FileTransferState.Completed)) return;
                if (row.Transfer.State == FileTransferState.Cancelled && value.State != FileTransferState.Cancelled)
                    return;
                var stateChanged = row.Transfer.State != value.State;
                var checkpointChanged = stateChanged || row.Transfer.UploadId != value.UploadId ||
                                        row.Transfer.TusEndpoint != value.TusEndpoint ||
                                        row.Transfer.SourceSha256 != value.SourceSha256;
                row.Transfer = value;
                SaveTransfers(!checkpointChanged && value.State == FileTransferState.Uploading);
                if (stateChanged) RefreshRows();
            });
            var result = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                Stream OpenSource()
                {
                    var source = new FileInfo(row.SourcePath);
                    if (!source.Exists || source.Length != row.Transfer.Size ||
                        source.LastWriteTimeUtc != row.SourceModifiedUtc)
                        throw new FileSourceChangedException();
                    return new FileStream(row.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                }
                return batch is null
                    ? _transfers.UploadAsync(row.Transfer.FileName, null, row.Transfer.Size, OpenSource,
                        progress: progress, cancellationToken: token, resume: row.Transfer)
                    : batch.UploadAsync(row.Transfer.FileName, row.Transfer.Size, OpenSource, progress, row.Transfer, token);
            }, token);
            // The server can confirm completion while pause or access retirement is in flight.
            // Keep that confirmed checkpoint and suppress the publication below until an explicit retry.
            if (Transfers.Contains(row) && row.Transfer.State != FileTransferState.Cancelled) row.Transfer = result;
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            if (row.Transfer.State != FileTransferState.Cancelled)
                row.Transfer = _transfers.GetCheckpoint(row.Transfer) with { State = FileTransferState.Paused };
        }
        catch (Exception exception)
        {
            var cancelled = row.Transfer.State == FileTransferState.Cancelled || exception is AppApiException
            {
                ServerCode: ApiErrorCodes.FileUploadExpired
            };
            row.Failure = exception;
            row.Transfer = _transfers.GetCheckpoint(row.Transfer) with
            {
                State = cancelled ? FileTransferState.Cancelled : FileTransferState.Failed
            };
            Log.Logger.WriteSafeFailure(exception, "CatalogUploadOperation", instanceId: _instanceId);
        }
        finally
        {
            if (token.IsCancellationRequested) row.RequiresExplicitResume = true;
            row.IsRunning = false;
            row.Cancellation = null;
            if (!RejectUnstartedFailure(row, token)) SaveTransfers();
            RefreshRows();
        }

        if (row.IsRejected) return;
        if (row.IsCancelled) row.ScheduleDismiss();
        if (!token.IsCancellationRequested && row is { IsCancelling: false, Transfer.State: FileTransferState.Completed }) await PublishAsync(row);
    }

    /// <summary>Posts the latest upload progress at most once per pending UI dispatch.</summary>
    private sealed class UploadProgress(Action<FileTransferItem> update) : IProgress<FileTransferItem>
    {
        private readonly Lock _gate = new();
        private FileTransferItem? _latest;
        private bool _posted;

        public void Report(FileTransferItem value)
        {
            lock (_gate)
            {
                _latest = value;
                if (_posted) return;
                _posted = true;
            }
            Dispatcher.UIThread.Post(Apply, DispatcherPriority.Background);
        }

        private void Apply()
        {
            FileTransferItem? value;
            lock (_gate)
            {
                value = _latest;
                _latest = null;
                _posted = false;
            }
            if (value is not null) update(value);
        }
    }

    private bool RejectUnstartedFailure(FileUploadRow row, CancellationToken token)
    {
        if (token.IsCancellationRequested || row.IsCancelling || row.Failure is not { } failure ||
            FileTransferFailure.IsRetryable(failure)) return false;

        var expired = failure is AppApiException { ServerCode: ApiErrorCodes.FileUploadExpired };
        if (!expired && (row.IsRestored || !_transfers.TryForgetUnstarted(row.Transfer))) return false;

        // Keep the error notification alive until its normal expiry. Exclude the row from
        // checkpoints only after the replacement has been saved successfully.
        row.SetRejected(true);
        if (!SaveTransfers())
        {
            row.SetRejected(false);
            _setStatus(TextValue.Resource("UiCouldNotSaveUploadQueue"));
        }
        else if (expired)
        {
            _transfers.ForgetFinished(row.Transfer.TransferId);
        }
        return true;
    }

    internal void RemoveRejected(FileUploadRow row)
    {
        if (!row.IsRejected) return;
        Transfers.Remove(row);
    }

    internal Task CancelAsync(Models.Files.FileUploadRow row)
    {
        return Track(CancelTransferAsync(row));
    }

    private async Task CancelTransferAsync(Models.Files.FileUploadRow row)
    {
        if (_uploadAccess is not { } access || _lifetime.IsCancellationRequested ||
            !Transfers.Contains(row) || row.IsCancelling ||
            row.Transfer.State is FileTransferState.Completed or FileTransferState.Cancelled) return;
        var token = access.Token;
        row.IsWaitingInBatch = false;
        row.RequiresExplicitResume = true;
        row.IsCancelling = true;
        row.Refresh();
        if (row.Cancellation is { } cancellation) await cancellation.CancelAsync();
        try
        {
            var result = await _transfers.CancelAsync(row.Transfer, token);
            if (token.IsCancellationRequested) return;
            row.Failure = null;
            row.Transfer = result;
            SaveTransfers();
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            row.Transfer = _transfers.GetCheckpoint(row.Transfer);
            SaveTransfers();
            row.Failure = exception;
            Log.Logger.WriteSafeFailure(exception, "CatalogUploadOperation", instanceId: _instanceId);
        }
        finally
        {
            row.IsCancelling = false;
            row.Refresh();
            if (row.IsCancelled) row.ScheduleDismiss();
        }
    }

    // A restored checkpoint may have lost the reply to a previous create request.
    // Without an ID or an in-memory request, only the local entry can be removed.
    internal bool IsLocalOnly(FileUploadRow row) =>
        row.IsRestored && !row.IsRunning &&
        row.Transfer.State is (FileTransferState.Failed or FileTransferState.Paused or FileTransferState.Queued) &&
        !_transfers.HasUploadToCancel(row.Transfer);

    internal void Discard(FileUploadRow row)
    {
        if (_lifetime.IsCancellationRequested) return;
        var index = Transfers.IndexOf(row);
        if (index < 0 || !row.CanDiscard) return;

        Transfers.RemoveAt(index);
        if (!SaveTransfers())
        {
            Transfers.Insert(index, row);
            row.SetRemovalBlocked(true);
            _setStatus(TextValue.Resource("UiCouldNotSaveUploadQueue"));
            return;
        }

        if (IsLocalOnly(row)) _transfers.TryForgetUnstarted(row.Transfer);
        else _transfers.ForgetFinished(row.Transfer.TransferId);
        row.StopDismissTimer();
        RefreshRows();
    }

    private async Task<bool> ValidateCompletedAsync(Models.Files.FileUploadRow row, CancellationToken token)
    {
        if (_lifetime.IsCancellationRequested || !Transfers.Contains(row) || !row.CanBeginPublication ||
            row.Transfer.State != FileTransferState.Completed) return false;
        row.PublicationState = FileUploadRow.PublicationStage.Validating;
        row.Failure = null;
        row.Refresh();
        RefreshRows();
        try
        {
            var id = row.Transfer.UploadId ?? throw new AppApiException(AppApiError.InvalidResponse);
            var status = await _api.GetUploadStatusAsync(Address, Token, id, token);
            if (token.IsCancellationRequested || !Transfers.Contains(row)) return false;
            FileUploadConfirmation.RequireCompleted(status, id, row.Transfer.Size);
            row.PublicationState = FileUploadRow.PublicationStage.Ready;
            return true;
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            if (_lifetime.IsCancellationRequested || !Transfers.Contains(row)) return false;

            row.Failure = exception;
            Log.Logger.WriteSafeFailure(exception, "CatalogUploadOperation", instanceId: _instanceId);

            return false;
        }
        finally
        {
            if (row.IsValidating)
                row.PublicationState = FileUploadRow.PublicationStage.NeedsValidation;
            row.Refresh();
            RefreshRows();
        }
    }

    internal async Task ValidateRestoredTransfersAsync()
    {
        using var concurrency = new SemaphoreSlim(4, 4);
        await Task.WhenAll(Transfers
            .Where(row => row.Transfer.State == FileTransferState.Completed && row.CanAutoValidate).ToArray()
            .Select(async row =>
            {
                await concurrency.WaitAsync(_lifetime.Token);
                try
                {
                    if (!row.RequiresExplicitResume) await ResumeAsync(row);
                }
                finally
                {
                    concurrency.Release();
                }
            }));
    }

    private void RestoreTransfers()
    {
        var restored = _checkpoints.Read(Address);
        foreach (var saved in restored.Uploads)
            Transfers.Add(new Models.Files.FileUploadRow(this, saved.SourcePath, saved.SourceModifiedUtc,
                saved.Transfer with
                {
                    State = saved.Transfer.State == FileTransferState.Completed
                        ? FileTransferState.Completed
                        : FileTransferState.Paused
                },
                saved.Publication, saved.Transfer.State == FileTransferState.Completed)
            {
                RequiresExplicitResume = saved.RequiresExplicitResume,
                IsRestored = true
            });
        if (restored.HadErrors) RecoveryWarningText = TextValue.Resource("UiSomeUploadsCouldNotBeRestored");
    }

    private static bool IsPending(Models.Files.FileUploadRow row) =>
        !row.IsRejected && !row.IsPublished && row.Transfer.State != FileTransferState.Cancelled;

    private bool SaveTransfers(bool checkpoint = false)
    {
        return _checkpoints.TrySave(
            Transfers.Where(IsPending)
                .Select(row => new SavedFileUpload(row.SourcePath, row.SourceModifiedUtc, row.Transfer, row.Publication)
                {
                    RequiresExplicitResume = row.RequiresExplicitResume
                }),
            checkpoint);
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync();
        PauseWaitingUploads();
        ClearDeferredSelections();
        RetireAccess();
        await Task.WhenAll(_work.ToArray());
        await _checkpoints.FlushAsync();
        foreach (var transfer in Transfers) transfer.StopDismissTimer();
        _lifetime.Dispose();
    }
}
