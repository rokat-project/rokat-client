using Rokat.Client.Core.Files;

namespace Rokat.Client.Core.Text;

/// <summary>Uploads an immutable message selection after submission and publishes it atomically, retaining checkpoints for retry.</summary>
public sealed class TextAttachmentSend
{
    private readonly FileTransferCoordinator _uploads;
    private readonly Func<SendMessageRequest, CancellationToken, Task> _publish;
    private readonly Action<Exception>? _reportFailure;
    private readonly FileAttachmentDraft[] _files;
    private readonly FileTransferItem[] _transfers;
    private readonly Lock _gate = new();
    private readonly Guid _requestId = Guid.NewGuid();
    private CancellationTokenSource? _cancellation;
    private Task _work = Task.CompletedTask;
    private readonly AttachmentSubmission _submission = new();
    private TextContextKey? _confirmationContext;
    private Uri? _confirmationServer;
    private Exception? _failure;

    public TextAttachmentSend(Guid channelId, string content, Guid? replyToMessageId,
        IEnumerable<FileAttachmentDraft> files, FileTransferCoordinator uploads,
        Func<SendMessageRequest, CancellationToken, Task> publish, Action<Exception>? reportFailure = null)
    {
        ChannelId = channelId != Guid.Empty
            ? channelId
            : throw new ArgumentException("Channel is required.", nameof(channelId));
        Content = content;
        ReplyToMessageId = replyToMessageId;
        _files = [.. files];
        Files = Array.AsReadOnly(_files);
        if (_files.Length < 1 || _files.Length > FileUploadPolicyDto.MaximumAttachmentsPerMessage ||
            _files.Any(file => file.Size <= 0 || string.IsNullOrEmpty(file.SourcePath)))
            throw new ArgumentException("Local attachments are required.", nameof(files));
        if (!TextCompositionPolicy.CanSubmit(content, _files) ||
            _files.Select(file => file.DraftId).Distinct().Count() != _files.Length ||
            _files.Any(file => file.DraftId == Guid.Empty) || replyToMessageId == Guid.Empty)
            throw new ArgumentException("The attachment message is invalid.", nameof(files));
        _uploads = uploads;
        _publish = publish;
        _reportFailure = reportFailure;
        _transfers = [.. _files
            .Select(file => new FileTransferItem(Guid.NewGuid(), Guid.NewGuid(), file.FileName, file.Size))];
    }

    public Guid ClientMessageId { get; } = Guid.NewGuid();
    public Guid ChannelId { get; }
    public string Content { get; }
    private Guid? ReplyToMessageId { get; }
    public IReadOnlyList<FileAttachmentDraft> Files { get; }

    public long TransferredBytes
    {
        get
        {
            lock (_gate)
            {
                return _transfers.Sum(file => file.TransferredBytes);
            }
        }
    }

    public event Action? Changed;

    public Task WaitAsync()
    {
        lock (_gate)
        {
            return _work;
        }
    }

    public TextAttachmentSendState State
    {
        get
        {
            lock (_gate)
            {
                return _submission.State;
            }
        }
    }

    public Exception? Failure
    {
        get
        {
            lock (_gate)
            {
                return _failure;
            }
        }
    }

    public bool CanCancel
    {
        get
        {
            lock (_gate)
            {
                return _submission.CanCancel;
            }
        }
    }

    public double Progress
    {
        get
        {
            lock (_gate)
            {
                return 100d * _transfers.Sum(file => file.TransferredBytes) / _files.Sum(file => file.Size);
            }
        }
    }

    internal void BindConfirmationContext(TextContextKey context, Uri serverAddress)
    {
        lock (_gate)
        {
            if (_confirmationContext is { } existing && (existing != context || _confirmationServer != serverAddress))
                throw new InvalidOperationException("An attachment submission belongs to one server and profile.");
            _confirmationContext = context;
            _confirmationServer = serverAddress;
        }
    }

    internal void ConfirmPublished(TextContextKey context, Uri serverAddress, MessageDto message)
    {
        lock (_gate)
        {
            if (!_submission.PublicationStarted || _submission.IsConfirmed || _confirmationContext != context ||
                _confirmationServer != serverAddress ||
                message.AuthorId != context.ProfileId || message.ChannelId != ChannelId ||
                message.ClientMessageId != ClientMessageId) return;
            _submission.Confirm();
            _failure = null;
            foreach (var transfer in _transfers) _uploads.Forget(transfer.TransferId);
        }

        Changed?.Invoke();
    }

    public Task SendAsync(CancellationToken lifetime = default)
    {
        lock (_gate)
        {
            if (!_submission.TryBegin()) return _work;
            _failure = null;
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            _work = Task.Run(() => RunAsync(_cancellation.Token), CancellationToken.None);
        }

        Changed?.Invoke();
        return _work;
    }

    public async Task CancelAsync()
    {
        Task work;
        lock (_gate)
        {
            if (!_submission.TryCancel()) return;
            _cancellation?.Cancel();
            work = _work;
        }

        await work.ConfigureAwait(false);
        lock (_gate)
        {
            if (_submission.IsConfirmed)
                return;
        }

        // Ready, unreferenced objects are removed by server TTL. Cancel unfinished intents immediately.
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var transfer in _transfers.Where(file => file.State != FileTransferState.Completed))
            try
            {
                await _uploads.CancelAsync(transfer, cleanup.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
            }

        lock (_gate)
        {
            _submission.FinishCancellation();
        }

        foreach (var transfer in _transfers) _uploads.Forget(transfer.TransferId);
        Changed?.Invoke();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var publishing = false;
        try
        {
            var limits = await _uploads.RefreshPolicyAsync(cancellationToken).ConfigureAwait(false);
            if (_files.Any(file => file.Size > limits.MaxFileSizeBytes))
                throw new Transport.AppApiException(Transport.AppApiError.RequestFailed, ApiErrorCodes.FileTooLarge);
            if (_files.Sum(file => file.Size) > limits.MaxMessageAttachmentsBytes)
                throw new Transport.AppApiException(Transport.AppApiError.RequestFailed, ApiErrorCodes.FileSumExceeded);
            var refreshUploadPolicy = false;
            for (var index = 0; index < _files.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var checkpoint = _transfers[index];
                // An ambiguous publication must replay the exact same IDs. Only an explicit rejection
                // warrants checking which sources were removed while this message was pending.
                var state = checkpoint.State;
                if (state == FileTransferState.Completed && _submission.RequiresSourceCheck)
                    state = await _uploads.RecheckSourceAsync(checkpoint, cancellationToken).ConfigureAwait(false);
                if (state == FileTransferState.Completed) continue;
                var file = _files[index];
                var slot = index;
                if (state == FileTransferState.Cancelled || checkpoint.State == FileTransferState.Completed)
                {
                    _uploads.Forget(checkpoint.TransferId);
                    // Restored uploads keep their identity and resume from a fresh status and Tus offset.
                    // Removed uploads need a new intent, still bound to the original file contents.
                    var next = state == FileTransferState.Cancelled
                        ? new FileTransferItem(Guid.NewGuid(), Guid.NewGuid(), file.FileName, file.Size,
                            SourceSha256: checkpoint.SourceSha256)
                        : checkpoint with { State = FileTransferState.Paused, TusEndpoint = null, TransferredBytes = 0 };
                    lock (_gate) _transfers[index] = next;
                }

                var progress = new TransferProgress(value =>
                {
                    lock (_gate)
                    {
                        _transfers[slot] = value;
                    }

                    Changed?.Invoke();
                });
                var result = await _uploads.UploadAsync(file.FileName, file.ContentType, file.Size,
                        () => OpenSource(file), ChannelId, progress, _transfers[index], refreshUploadPolicy,
                        cancellationToken)
                    .ConfigureAwait(false);
                lock (_gate)
                {
                    _transfers[index] = result;
                }

                refreshUploadPolicy = true;
            }

            Guid[] uploadIds;
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                uploadIds = [.. _transfers.Select(file => file.RequireCompletedUploadId())];
                _submission.BeginPublication();
            }

            Changed?.Invoke();
            publishing = true;
            await _publish(new SendMessageRequest(_requestId, ChannelId, ClientMessageId, Content, ReplyToMessageId,
                uploadIds), cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                _submission.Confirm();
                _failure = null;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            bool report;
            lock (_gate)
            {
                _failure = _submission.IsConfirmed ? null : exception;
                _submission.Fail(publishing &&
                    exception is Transport.AppApiException { ServerCode: ApiErrorCodes.FileSourceUnavailable });
                report = !_submission.IsConfirmed;
            }

            if (report && !cancellationToken.IsCancellationRequested) _reportFailure?.Invoke(exception);
        }
        finally
        {
            lock (_gate)
            {
                _submission.FinishRun();
                _cancellation?.Dispose();
                _cancellation = null;
                if (_submission.State == TextAttachmentSendState.Sent)
                    foreach (var transfer in _transfers)
                        _uploads.Forget(transfer.TransferId);
            }

            Changed?.Invoke();
        }
    }

    private static void ValidateSource(FileAttachmentDraft file)
    {
        var source = new FileInfo(file.SourcePath);
        if (!source.Exists || source.Length != file.Size || source.LastWriteTimeUtc != file.SourceModifiedUtc)
            throw new FileSourceChangedException();
    }

    private static FileStream OpenSource(FileAttachmentDraft file)
    {
        ValidateSource(file);
        return new FileStream(file.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    /// <summary>Captures resumable checkpoints synchronously before an upload failure can return.</summary>
    private sealed class TransferProgress(Action<FileTransferItem> update) : IProgress<FileTransferItem>
    {
        public void Report(FileTransferItem value)
        {
            update(value);
        }
    }
}

public enum TextAttachmentSendState
{
    Queued,
    Uploading,
    Publishing,
    Failed,
    Sent,
    Cancelled
}
