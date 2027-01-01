namespace Rokat.Client.Core.Files;

/// <summary>Defines client-side validation limits agreed for file uploads and message attachments.</summary>
public sealed record FileTransferLimits(
    long MaxFileSizeBytes = 104_857_600,
    int MaxAttachmentsPerMessage = 10,
    long MaxMessageAttachmentsBytes = 524_288_000,
    long StorageQuotaBytes = 10_737_418_240);

/// <summary>Tracks a local transfer whose FileId is assigned before the server binds an UploadId.</summary>
public sealed record FileTransferItem(
    Guid TransferId,
    Guid FileId,
    string FileName,
    long Size,
    FileTransferState State = FileTransferState.Queued,
    long TransferredBytes = 0,
    string? Error = null,
    Guid? UploadId = null,
    Uri? TusEndpoint = null,
    string? SourceSha256 = null)
{
    public double Progress => Size <= 0 ? 0 : Math.Clamp((double)TransferredBytes / Size, 0, 1);

    [System.Text.Json.Serialization.JsonIgnore]
    public long AttemptTransferredBytes { get; init; }

    internal Guid RequireCompletedUploadId()
    {
        if (State != FileTransferState.Completed || UploadId is not { } id || id == Guid.Empty)
            throw new InvalidOperationException("Publication requires a confirmed upload identity.");
        return id;
    }
}

/// <summary>Describes a local source selected for a message without starting a server upload.</summary>
public sealed record FileAttachmentDraft(
    Guid DraftId,
    string FileName,
    long Size,
    string SourcePath,
    DateTime SourceModifiedUtc,
    string? ContentType = null)
{
    public string SizeText => Size switch
    {
        < 1024 => $"{Size} B",
        < 1_048_576 => $"{Size / 1024d:0.#} KiB",
        _ => $"{Size / 1_048_576d:0.#} MiB"
    };
}

/// <summary>Represents the lifecycle state of a client file transfer.</summary>
public enum FileTransferState
{
    Queued,
    Uploading,
    Paused,
    Completed,
    Failed,
    Cancelled
}

/// <summary>Validates and tracks file transfers without coupling the client to a transport implementation.</summary>
public sealed class FileTransferQueue(FileTransferLimits? limits = null)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, FileTransferItem> _items = new();
    private readonly Lock _policyGate = new();
    private long _policyVersion = -1;
    public FileTransferLimits Limits { get; private set; } = limits ?? new FileTransferLimits();

    internal void ApplyPolicy(FileUploadPolicyDto policy)
    {
        var updated = new FileTransferLimits(policy.MaximumFileSizeBytes,
            FileUploadPolicyDto.MaximumAttachmentsPerMessage,
            FileUploadPolicyDto.MaximumMessageAttachmentsBytes, policy.QuotaBytes);
        if (updated.MaxFileSizeBytes <= 0 || updated.StorageQuotaBytes < updated.MaxFileSizeBytes || policy.Version < 0)
            throw new Transport.AppApiException(Transport.AppApiError.InvalidResponse);

        lock (_policyGate)
        {
            if (policy.Version < _policyVersion) return;
            Limits = updated;
            _policyVersion = policy.Version;
        }
    }

    public FileTransferItem Enqueue(Guid fileId, string fileName, long size, Guid? transferId = null)
    {
        if (transferId == Guid.Empty) throw new ArgumentException("Transfer id is required.", nameof(transferId));
        if (fileId == Guid.Empty) throw new ArgumentException("File id is required.", nameof(fileId));
        if (string.IsNullOrWhiteSpace(fileName))
            throw new ArgumentException("File name is required.", nameof(fileName));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        if (size > Limits.MaxFileSizeBytes)
            throw new ArgumentOutOfRangeException(nameof(size), "File exceeds the configured limit.");
        var item = new FileTransferItem(transferId ?? Guid.NewGuid(), fileId, fileName, size);
        return !_items.TryAdd(item.TransferId, item)
            ? throw new InvalidOperationException("Transfer id already exists.")
            : item;
    }

    // A bound checkpoint can represent bytes the server already accepted before a policy change.
    internal void RestoreUpload(FileTransferItem item)
    {
        if (item.UploadId is null || item.UploadId != item.FileId || !_items.TryAdd(item.TransferId, item))
            throw new InvalidOperationException("The transfer must have a unique, bound upload identity.");
    }

    public IReadOnlyList<FileTransferItem> GetAll()
    {
        return (FileTransferItem[])[.. _items.Values.OrderBy(item => item.TransferId)];
    }

    public bool TryGet(Guid transferId, out FileTransferItem item)
    {
        return _items.TryGetValue(transferId, out item!);
    }

    public bool Update(FileTransferItem item)
    {
        if (item.TransferId == Guid.Empty || item.FileId == Guid.Empty || item.Size <= 0 ||
            item.UploadId == Guid.Empty || (item.UploadId is { } boundUpload && item.FileId != boundUpload) ||
            !Enum.IsDefined(item.State) || item.TransferredBytes < 0 || item.TransferredBytes > item.Size ||
            item.AttemptTransferredBytes < 0 || item.AttemptTransferredBytes > item.Size ||
            (item.State == FileTransferState.Completed &&
             (item.TransferredBytes != item.Size || item.UploadId is null)))
            throw new ArgumentException("The transfer checkpoint is invalid.", nameof(item));
        while (_items.TryGetValue(item.TransferId, out var current))
        {
            if (current.FileName != item.FileName || current.Size != item.Size ||
                (current.UploadId is null && item.UploadId is null && current.FileId != item.FileId) ||
                (current.UploadId is { } uploadId && item.UploadId != uploadId) ||
                (current.TusEndpoint is { } endpoint && item.TusEndpoint != endpoint) ||
                (current.SourceSha256 is { } source &&
                 !string.Equals(source, item.SourceSha256, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(
                    "A transfer checkpoint cannot change the source or upload identity.");
            if (current.State is FileTransferState.Completed or FileTransferState.Cancelled && item != current)
                return false;
            if (_items.TryUpdate(item.TransferId, item, current)) return true;
        }

        return false;
    }

    public void Remove(Guid transferId)
    {
        _items.TryRemove(transferId, out _);
    }
}
