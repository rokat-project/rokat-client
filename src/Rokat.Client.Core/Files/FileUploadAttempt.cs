namespace Rokat.Client.Core.Files;

/// <summary>Owns a resumable upload attempt, its source identity, acknowledged offset and confirmation lifecycle.</summary>
internal sealed class FileUploadAttempt
{
    private long _attemptStartOffset;

    public FileUploadAttempt(FileTransferItem transfer, string fileName, long length)
    {
        if (transfer.TransferId == Guid.Empty || transfer.FileId == Guid.Empty || length <= 0 ||
            transfer.FileName != fileName || transfer.Size != length || transfer.TransferredBytes < 0 ||
            transfer.UploadId == Guid.Empty || (transfer.UploadId is { } uploadId && transfer.FileId != uploadId) ||
            transfer.TransferredBytes > length || !Enum.IsDefined(transfer.State))
            throw new ArgumentException("The upload checkpoint does not describe this source.", nameof(transfer));
        if (transfer.State is FileTransferState.Completed or FileTransferState.Cancelled)
            throw new InvalidOperationException("A completed or cancelled transfer cannot be uploaded again.");
        Current = transfer with { AttemptTransferredBytes = 0 };
        _attemptStartOffset = length;
    }

    public FileTransferItem Current { get; private set; }
    private int ConsecutiveFailures { get; set; }
    public bool CanRetry => ConsecutiveFailures < 3;

    public void VerifySource(string sha256)
    {
        if ((Current.UploadId is not null && Current.SourceSha256 is null) ||
            (Current.SourceSha256 is { } previous &&
             !string.Equals(previous, sha256, StringComparison.OrdinalIgnoreCase)))
            throw new FileSourceChangedException();
        Current = Current with { SourceSha256 = sha256 };
    }

    public void BindUpload(Guid uploadId)
    {
        if (uploadId == Guid.Empty) throw new ArgumentException("Upload id is required.", nameof(uploadId));
        if (Current.UploadId is { } previous && previous != uploadId)
            throw new InvalidOperationException("A transfer cannot change its upload identity.");
        Current = Current with
        {
            FileId = uploadId,
            UploadId = uploadId,
            State = FileTransferState.Uploading,
            Error = null
        };
    }

    public void BindEndpoint(Uri endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (Current.TusEndpoint is { } previous && previous != endpoint)
            throw new InvalidOperationException("A transfer cannot change its upload endpoint.");
        Current = Current with { TusEndpoint = endpoint };
    }

    public void StartAt(long offset)
    {
        RequireOffset(offset);
        _attemptStartOffset = offset;
    }

    public void RecoverAt(long previousOffset, long offset)
    {
        RequireOffset(offset);
        if (offset > previousOffset) ResetFailures();
    }

    public void AcknowledgeChunk(long previousOffset, long offset)
    {
        RequireOffset(offset);
        if (offset <= previousOffset) throw new InvalidDataException("The upload acknowledgement did not advance.");
        ResetFailures();
    }

    public void ResetFailures() => ConsecutiveFailures = 0;

    public void ReportProgress(long offset)
    {
        RequireOffset(offset);
        Current = Current with
        {
            TransferredBytes = offset,
            AttemptTransferredBytes = Math.Max(0, offset - _attemptStartOffset)
        };
    }

    public TimeSpan ScheduleRetry()
    {
        return !CanRetry
            ? throw new InvalidOperationException("The upload retry allowance is exhausted.")
            : TimeSpan.FromMilliseconds(250 * ++ConsecutiveFailures);
    }

    public void Interrupt(bool cancelled)
    {
        Current = Current with
        {
            State = cancelled ? FileTransferState.Cancelled : FileTransferState.Paused
        };
    }

    public void Fail(bool expired)
    {
        Current = Current with
        {
            State = expired ? FileTransferState.Cancelled : FileTransferState.Failed,
            Error = "FileTransferFailed"
        };
    }

    public FileTransferItem ConfirmCompleted()
    {
        Current = Current with
        {
            State = FileTransferState.Completed,
            TransferredBytes = Current.Size,
            AttemptTransferredBytes = Math.Max(0, Current.Size - _attemptStartOffset),
            Error = null
        };
        return Current;
    }

    private void RequireOffset(long offset)
    {
        if (offset < 0 || offset > Current.Size) throw new InvalidDataException("The upload offset is invalid.");
    }
}
