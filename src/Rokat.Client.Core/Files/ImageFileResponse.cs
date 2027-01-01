namespace Rokat.Client.Core.Files;

public sealed record ImageFileResponse(string? EntityTag, byte[]? Content);

public sealed record CachedImageFile(byte[]? Content, string Digest, bool CanRetain, string? EntityTag);

public sealed record ImageMemoryValidator(string EntityTag, string Digest);

/// <summary>Identifies image bytes independently of the publication used to authorize a read.</summary>
public sealed record ImageFileKey(Uri ServerAddress, Guid InstanceId, Guid UserId, Guid FileId, bool Preview)
{
    public bool AudioPreview { get; init; }

    public string StorageId => ImageFileCache.Hash(
        $"{(AudioPreview ? "audio-v1" : "v1")}|{ServerAddress.AbsoluteUri}|{InstanceId:D}|{UserId:D}|{FileId:D}|{Preview}");
}
