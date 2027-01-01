using System.Text.Json;

namespace Rokat.Client.Core.Files;

public sealed record SavedFileUpload(
    string SourcePath,
    DateTime SourceModifiedUtc,
    FileTransferItem Transfer,
    CatalogUploadPublication Publication)
{
    public bool RequiresExplicitResume { get; init; }
}

public sealed record CatalogUploadPublication(Guid RequestId, Guid? FolderId);

public sealed record FileUploadCheckpointRead(IReadOnlyList<SavedFileUpload> Uploads, bool HadErrors);

/// <summary>Restores only structurally valid, origin-bound upload checkpoints without blocking the enclosing chat.</summary>
public static class FileUploadCheckpointStore
{
    public static FileUploadCheckpointRead Read(string path, Uri serverAddress, IProfileFileAccess? fileAccess = null)
    {
        List<SavedFileUpload> uploads = [];
        var hadErrors = false;
        try
        {
            using var document = JsonDocument.Parse(fileAccess?.Read(path) ?? File.ReadAllBytes(path));
            if (document.RootElement.ValueKind != JsonValueKind.Array) return new FileUploadCheckpointRead([], true);
            HashSet<Guid> transferIds = [];
            foreach (var element in document.RootElement.EnumerateArray())
                try
                {
                    var saved = element.Deserialize(ClientCoreJsonContext.Default.SavedFileUpload);
                    if (!IsValid(saved, serverAddress) || !transferIds.Add(saved!.Transfer.TransferId))
                    {
                        hadErrors = true;
                        continue;
                    }

                    if (saved.Transfer.State != FileTransferState.Cancelled) uploads.Add(saved);
                }
                catch (JsonException)
                {
                    hadErrors = true;
                }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            hadErrors = true;
        }

        return new FileUploadCheckpointRead(uploads, hadErrors);
    }

    private static bool IsValid(SavedFileUpload? saved, Uri serverAddress)
    {
        if (saved is not { Transfer: { } transfer, Publication: { } publication } ||
            string.IsNullOrWhiteSpace(saved.SourcePath) ||
            !Path.IsPathFullyQualified(saved.SourcePath) || saved.SourceModifiedUtc == default ||
            transfer.TransferId == Guid.Empty || transfer.FileId == Guid.Empty ||
            string.IsNullOrWhiteSpace(transfer.FileName) ||
            transfer.Size <= 0 || transfer.TransferredBytes < 0 || transfer.TransferredBytes > transfer.Size ||
            !Enum.IsDefined(transfer.State) || transfer.UploadId == Guid.Empty ||
            publication.RequestId == Guid.Empty || publication.FolderId == Guid.Empty) return false;
        if (transfer is { TransferredBytes: > 0, UploadId: null }) return false;
        if (transfer.UploadId is { } uploadId && transfer.FileId != uploadId) return false;
        if (transfer.SourceSha256 is { } fingerprint &&
            (fingerprint.Length != 64 || !fingerprint.All(Uri.IsHexDigit))) return false;
        if (transfer.UploadId is not null &&
            (transfer.SourceSha256 is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit))) return false;
        if (transfer.State == FileTransferState.Completed &&
            (transfer.UploadId is null || transfer.TransferredBytes != transfer.Size)) return false;
        return transfer.TusEndpoint is not { } endpoint ||
               (FileUploadEndpointPolicy.IsSameOrigin(serverAddress, endpoint) && transfer.UploadId is not null);
    }
}
