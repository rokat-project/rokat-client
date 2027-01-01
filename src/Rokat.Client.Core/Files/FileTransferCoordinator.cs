using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Rokat.Client.Core.Transport;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Core.Files;

/// <summary>Coordinates resumable uploads within one pinned server/profile/scope session.</summary>
public sealed class FileTransferCoordinator(
    IFileApi api,
    Uri serverAddress,
    FileUploadScope scope,
    string accessToken,
    FileTransferLimits? limits = null)
{
    private string _accessToken = accessToken;
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _activeUploads = new();
    private readonly ConcurrentDictionary<Guid, CreateFileUploadRequest> _unconfirmedIntents = new();
    private readonly FileTransferQueue _queue = new(limits);

    public IReadOnlyList<FileTransferItem> Transfers => _queue.GetAll();

    /// <summary>Returns the last checkpoint from the worker, including updates not yet presented by the UI.</summary>
    public FileTransferItem GetCheckpoint(FileTransferItem transfer)
    {
        return _queue.TryGet(transfer.TransferId, out var current) ? current : transfer;
    }

    public async Task<FileTransferLimits> RefreshPolicyAsync(CancellationToken cancellationToken = default)
    {
        var policy = await api.GetUploadPolicyAsync(serverAddress, _accessToken, cancellationToken)
            .ConfigureAwait(false);
        _queue.ApplyPolicy(policy);
        return _queue.Limits;
    }

    /// <summary>Rechecks a completed upload only after the server rejected the attachment sources.</summary>
    internal async Task<FileTransferState> RecheckSourceAsync(FileTransferItem transfer,
        CancellationToken cancellationToken)
    {
        if (transfer.State != FileTransferState.Completed || transfer.UploadId is not { } uploadId)
            throw new InvalidOperationException("A completed upload is required.");
        FileUploadStatusDto status;
        try
        {
            status = await api.GetUploadStatusAsync(serverAddress, _accessToken, uploadId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AppApiException exception) when (exception.ServerCode is ApiErrorCodes.FileSourceUnavailable
                                                   or ApiErrorCodes.FileNotFound or ApiErrorCodes.FileUploadExpired)
        {
            return FileTransferState.Cancelled;
        }

        if (FileUploadConfirmation.IsCompleted(status, uploadId, transfer.Size)) return FileTransferState.Completed;
        return status.State is "Cancelled" or "Expired" ? FileTransferState.Cancelled : FileTransferState.Paused;
    }

    /// <summary>Refreshes the server policy once for a group of uploads.</summary>
    public async Task<UploadBatch> PrepareUploadsAsync(CancellationToken cancellationToken = default)
    {
        var limits = await RefreshPolicyAsync(cancellationToken).ConfigureAwait(false);
        return new UploadBatch(this, limits);
    }

    /// <summary>Uploads a selection using the policy obtained when the selection was prepared.</summary>
    public sealed class UploadBatch
    {
        private readonly FileTransferCoordinator _owner;

        internal UploadBatch(FileTransferCoordinator owner, FileTransferLimits limits)
        {
            _owner = owner;
            Limits = limits;
        }

        public FileTransferLimits Limits { get; }

        public Task<FileTransferItem> UploadAsync(string fileName, long length, Func<Stream> openStream,
            IProgress<FileTransferItem>? progress, FileTransferItem resume, CancellationToken cancellationToken) =>
            _owner.UploadAsync(fileName, null, length, openStream, null, progress, resume, false, cancellationToken);
    }

    /// <summary>Checks whether this session has a live request or a server upload to cancel.</summary>
    public bool HasUploadToCancel(FileTransferItem transfer)
    {
        if (_activeUploads.ContainsKey(transfer.TransferId) || _unconfirmedIntents.ContainsKey(transfer.TransferId))
            return true;
        var current = GetCheckpoint(transfer);
        return current.UploadId is not null || current.TusEndpoint is not null;
    }

    /// <summary>Forgets a failed transfer only when no server intent needs to be recovered or cancelled.</summary>
    public bool TryForgetUnstarted(FileTransferItem transfer)
    {
        if (HasUploadToCancel(transfer)) return false;
        _queue.Remove(transfer.TransferId);
        return true;
    }

    internal void Forget(Guid transferId)
    {
        _queue.Remove(transferId);
        _unconfirmedIntents.TryRemove(transferId, out _);
    }

    public void ForgetFinished(Guid transferId)
    {
        if (_queue.TryGet(transferId, out var transfer) &&
            transfer.State is FileTransferState.Completed or FileTransferState.Cancelled)
            _queue.Remove(transferId);
    }

    public void UpdateAccessToken(string accessToken)
    {
        _accessToken = string.IsNullOrWhiteSpace(accessToken)
            ? throw new ArgumentException("Access token is required.", nameof(accessToken))
            : accessToken;
    }

    public Task<FileTransferItem> UploadAsync(string fileName, string? contentType, long length,
        Func<Stream> openStream, Guid? channelId = null, IProgress<FileTransferItem>? progress = null,
        CancellationToken cancellationToken = default, FileTransferItem? resume = null)
    {
        return UploadAsync(fileName, contentType, length, openStream, channelId, progress, resume, true,
            cancellationToken);
    }

    /// <summary>Allows an attachment submission to reuse the policy it just refreshed for its first pending file.</summary>
    internal async Task<FileTransferItem> UploadAsync(string fileName, string? contentType, long length,
        Func<Stream> openStream, Guid? channelId, IProgress<FileTransferItem>? progress,
        FileTransferItem? resume, bool refreshPolicy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(openStream);
        var started = Stopwatch.GetTimestamp();
        cancellationToken.ThrowIfCancellationRequested();
        if (refreshPolicy) await RefreshPolicyAsync(cancellationToken).ConfigureAwait(false);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        var transfer = resume ?? new FileTransferItem(Guid.NewGuid(), Guid.NewGuid(), fileName, length);
        if (resume is not null && _queue.TryGet(resume.TransferId, out var checkpoint)) transfer = checkpoint;
        var attempt = new FileUploadAttempt(transfer, fileName, length);
        var retryCount = 0L;
        var attachmentSourceMissing = false;
        Exception? lastRetryFailure = null;
        if (transfer.UploadId is null) CheckSize();
        if (!_queue.TryGet(transfer.TransferId, out _))
        {
            if (transfer.UploadId.HasValue) _queue.RestoreUpload(transfer);
            else _queue.Enqueue(transfer.FileId, fileName, length, transfer.TransferId);
        }
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_activeUploads.TryAdd(transfer.TransferId, finished))
            throw new InvalidOperationException("This transfer already has an active upload attempt.");
        try
        {
            // A restored upload may already be complete even if the original file has moved.
            // The server's immutable upload ID and expected length identify the completed object.
            FileUploadStatusDto? initialStatus = null;
            if (transfer.UploadId is { } existingId)
            {
                initialStatus = await ReadStatusAsync(existingId, cancellationToken).ConfigureAwait(false);
                if (UploadConfirmed(initialStatus, existingId)) return Finish();
                if (initialStatus.State == "Completing")
                {
                    attempt.BindUpload(existingId);
                    PublishState(attempt.Current);
                    return await AwaitConfirmationAsync(existingId).ConfigureAwait(false);
                }
                CheckSize();
            }
            await using var source = openStream();
            if (!source.CanSeek || source.Length != length) throw new FileSourceChangedException();
            source.Position = 0;
            var fingerprint =
                Convert.ToHexString(await SHA256.HashDataAsync(source, cancellationToken).ConfigureAwait(false));
            attempt.VerifySource(fingerprint);
            PublishState(attempt.Current);
            cancellationToken.ThrowIfCancellationRequested();
            var uploadId = transfer.UploadId ?? await CreateTrackedIntentAsync(transfer.TransferId,
                new CreateFileUploadRequest(Guid.NewGuid(), scope, fileName, contentType, length, channelId,
                    transfer.TransferId.ToString("N")), cancellationToken).ConfigureAwait(false);
            attempt.BindUpload(uploadId);
            PublishState(attempt.Current);
            Uri? tusEndpoint = null;
            long? lastObservedOffset = null;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var status = initialStatus ?? await ReadStatusAsync(uploadId, cancellationToken).ConfigureAwait(false);
                initialStatus = null;
                if (UploadConfirmed(status, uploadId)) return Finish();
                if (status.State == "Completing") break;
                if (tusEndpoint is null)
                {
                    tusEndpoint = transfer.TusEndpoint ?? (status.TusEndpoint is { } bound
                        ? new Uri(serverAddress, bound)
                        : await api.CreateTusUploadAsync(new Uri(serverAddress, "/api/v1/files/tus"), _accessToken,
                            uploadId, fileName, contentType, length, cancellationToken).ConfigureAwait(false));
                    FileUploadEndpointPolicy.RequireSameOrigin(serverAddress, tusEndpoint);
                    attempt.BindEndpoint(tusEndpoint);
                    PublishState(attempt.Current);
                }

                try
                {
                    var offset = await api.GetTusOffsetAsync(tusEndpoint, _accessToken, cancellationToken)
                        .ConfigureAwait(false);
                    if (lastObservedOffset is { } previousOffset)
                        ApplyServerOffset(offset, value => attempt.RecoverAt(previousOffset, value));
                    else
                        ApplyServerOffset(offset, attempt.StartAt);
                    lastObservedOffset = offset;
                    while (offset < length)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        source.Position = offset;
                        var chunk = Math.Min(1_048_576, length - offset);
                        await using var limited = new UploadChunkStream(source, chunk);
                        var before = offset;
                        offset = await api.UploadChunkAsync(tusEndpoint, _accessToken, limited, offset, length,
                            cancellationToken).ConfigureAwait(false);
                        ApplyServerOffset(offset, value => attempt.AcknowledgeChunk(before, value));
                        lastObservedOffset = offset;
                        attempt.ReportProgress(offset);
                        PublishState(attempt.Current);
                    }

                    break;
                }
                catch (AppApiException exception) when (exception.StatusCode is 404 or 409)
                {
                    // The server can finish and retire Tus between a status read and the next HEAD or PATCH.
                    status = await ReadStatusAsync(uploadId, cancellationToken).ConfigureAwait(false);
                    if (UploadConfirmed(status, uploadId)) return Finish();
                    if (status.State != "Completing") throw;
                    break;
                }
                catch (Exception exception) when (CanRetry(exception))
                {
                    await DelayRetryAsync(exception, cancellationToken).ConfigureAwait(false);
                }
            }

            return await AwaitConfirmationAsync(uploadId).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            attempt.Interrupt(_queue.TryGet(transfer.TransferId, out var latest) &&
                              latest.State == FileTransferState.Cancelled);
            PublishState(attempt.Current);
            throw;
        }
        catch (Exception exception)
        {
            attempt.Fail(attachmentSourceMissing ||
                         exception is AppApiException { ServerCode: ApiErrorCodes.FileUploadExpired } ||
                         (scope == FileUploadScope.VoiceMessage && attempt.Current.UploadId is not null &&
                          exception is AppApiException { ServerCode: ApiErrorCodes.FileNotFound }));
            PublishState(attempt.Current);
            var apiError = exception as AppApiException;
            if (!IsExpectedApiRejection(apiError))
                ClientFailureDiagnostics.Record(exception, "FileTransfer.Upload",
                    stage: "FinalFailure", channelId: channelId,
                    statusCode: apiError?.StatusCode, requestId: apiError?.RequestId,
                    failureCode: ApiErrorCodes.IsKnown(apiError?.ServerCode) ? apiError!.ServerCode : null,
                    durationMilliseconds: Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            throw;
        }
        finally
        {
            _activeUploads.TryRemove(transfer.TransferId, out _);
            finished.SetResult();
        }

        void CheckSize()
        {
            if (length > _queue.Limits.MaxFileSizeBytes)
                throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.FileTooLarge);
        }

        async Task<FileTransferItem> AwaitConfirmationAsync(Guid uploadId)
        {
            if (attempt.Current.TransferredBytes != length)
            {
                attempt.ReportProgress(length);
                PublishState(attempt.Current);
            }

            using var confirmation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            confirmation.CancelAfter(FileUploadConfirmation.MaximumWait);
            try
            {
                var waiting = Stopwatch.GetTimestamp();
                while (true)
                {
                    attempt.ResetFailures();
                    var status = await ReadStatusAsync(uploadId, confirmation.Token).ConfigureAwait(false);
                    if (UploadConfirmed(status, uploadId)) return Finish();
                    var delay = FileUploadConfirmation.NextPollDelay(status, Stopwatch.GetElapsedTime(waiting),
                        DateTimeOffset.UtcNow);
                    await Task.Delay(delay, confirmation.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (confirmation.IsCancellationRequested &&
                                                     !cancellationToken.IsCancellationRequested)
            {
                throw new AppApiException(AppApiError.Timeout);
            }
        }

        FileTransferItem Finish()
        {
            if (retryCount > 0 && lastRetryFailure is { } retryFailure)
                ClientFailureDiagnostics.Record(retryFailure, "FileTransfer.UploadRecovery",
                    ClientFailureLevel.Information, stage: "CompletedAfterRetry", channelId: channelId,
                    statusCode: (retryFailure as AppApiException)?.StatusCode,
                    requestId: (retryFailure as AppApiException)?.RequestId,
                    failureCode: "RetryRecovered",
                    durationMilliseconds: Stopwatch.GetElapsedTime(started).TotalMilliseconds, count: retryCount);
            var completed = attempt.ConfirmCompleted();
            PublishState(completed);
            return completed;
        }

        void PublishState(FileTransferItem item)
        {
            _queue.Update(item);
            progress?.Report(item);
        }

        static void ApplyServerOffset(long offset, Action<long> apply)
        {
            try
            {
                apply(offset);
            }
            catch (InvalidDataException)
            {
                throw new AppApiException(AppApiError.InvalidResponse);
            }
        }

        bool UploadConfirmed(FileUploadStatusDto status, Guid uploadId)
        {
            if (FileUploadConfirmation.IsCompleted(status, uploadId, length)) return true;
            if (status.State is "Cancelled" or "Expired")
                throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.FileUploadExpired);
            return false;
        }

        static bool IsExpectedApiRejection(AppApiException? exception)
        {
            if (exception is null) return false;
            if (exception.StatusCode is >= 400 and < 500 and not (408 or 429)) return true;
            return exception.ServerCode is ApiErrorCodes.FileTooLarge or ApiErrorCodes.FileQuotaExceeded or
                ApiErrorCodes.FileCountExceeded or ApiErrorCodes.FileSumExceeded or ApiErrorCodes.FileUploadExpired or
                ApiErrorCodes.FileSourceUnavailable;
        }

        bool CanRetry(Exception exception)
        {
            return attempt.CanRetry && !cancellationToken.IsCancellationRequested &&
                   exception is not OperationCanceledException &&
                   FileTransferFailure.IsRetryable(exception) &&
                    exception is IOException or HttpRequestException or TimeoutException
                        or AppApiException { Code: AppApiError.Unreachable or AppApiError.Timeout }
                        or AppApiException { Code: AppApiError.RequestFailed, StatusCode: >= 500 or 408 or 429 };
        }

        Task DelayRetryAsync(Exception exception, CancellationToken token)
        {
            retryCount++;
            lastRetryFailure = exception;
            return Task.Delay(
                ApiRetryDelay.WithJitter(attempt.ScheduleRetry(), (exception as AppApiException)?.RetryAfter),
                token);
        }

        async Task<FileUploadStatusDto> ReadStatusAsync(Guid uploadId, CancellationToken token)
        {
            while (true)
                try
                {
                    return await api.GetUploadStatusAsync(serverAddress, _accessToken, uploadId, token)
                        .ConfigureAwait(false);
                }
                catch (AppApiException exception) when (scope == FileUploadScope.MessageAttachment &&
                    exception.ServerCode is ApiErrorCodes.FileNotFound or ApiErrorCodes.FileSourceUnavailable)
                {
                    // An explicit retry can replace a missing upload, but an ambiguous Tus error must resume it.
                    attachmentSourceMissing = true;
                    throw;
                }
                catch (Exception exception) when (CanRetry(exception))
                {
                    await DelayRetryAsync(exception, token).ConfigureAwait(false);
                }
        }
    }

    private async Task<Guid> CreateTrackedIntentAsync(Guid transferId, CreateFileUploadRequest request,
        CancellationToken cancellationToken)
    {
        if (scope != FileUploadScope.Catalog)
            return (await api.CreateUploadAsync(serverAddress, _accessToken, request, cancellationToken)
                .ConfigureAwait(false)).UploadId;

        // An in-flight catalog creation must report its identity even if the transfer is paused or cancelled.
        try
        {
            var uploadId = await CreateIntentAsync(request, CancellationToken.None).ConfigureAwait(false);
            _unconfirmedIntents.TryRemove(transferId, out _);
            return uploadId;
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or TimeoutException
            or AppApiException { Code: AppApiError.Unreachable or AppApiError.Timeout or AppApiError.InvalidResponse }
            or AppApiException { StatusCode: >= 500 or 408 })
        {
            _unconfirmedIntents[transferId] = request;
            throw;
        }
    }

    private async Task<Guid> CreateIntentAsync(CreateFileUploadRequest request, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var intent = await api.CreateUploadAsync(serverAddress, _accessToken, request, deadline.Token)
                .ConfigureAwait(false);
            return intent.UploadId == Guid.Empty
                ? throw new AppApiException(AppApiError.InvalidResponse)
                : intent.UploadId;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AppApiException(AppApiError.Timeout);
        }
    }

    public async Task<FileTransferItem> CancelAsync(FileTransferItem transfer,
        CancellationToken cancellationToken = default)
    {
        if (scope == FileUploadScope.Catalog)
        {
            if (_activeUploads.TryGetValue(transfer.TransferId, out var active))
                await active.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            transfer = GetCheckpoint(transfer);
            if (transfer.State is FileTransferState.Completed or FileTransferState.Cancelled) return transfer;
            if (transfer.UploadId is null && _unconfirmedIntents.TryGetValue(transfer.TransferId, out var request))
            {
                // The first reply may have been lost after commit. Reuse the same idempotency key.
                var uploadId = await CreateIntentAsync(request, cancellationToken).ConfigureAwait(false);
                transfer = transfer with { FileId = uploadId, UploadId = uploadId };
                _queue.Update(transfer);
                _unconfirmedIntents.TryRemove(transfer.TransferId, out _);
            }
        }

        if (transfer.UploadId is { } id)
        {
            try
            {
                await api.CancelUploadIntentAsync(serverAddress, _accessToken, id, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (AppApiException exception) when (scope == FileUploadScope.Catalog &&
                                                    exception.ServerCode == ApiErrorCodes.FileNotFound)
            {
                // Retention already removed this intent. The local checkpoint can now be discarded.
            }
        }
        var cancelled = transfer with { State = FileTransferState.Cancelled };
        _queue.Update(cancelled);
        return cancelled;
    }
}
