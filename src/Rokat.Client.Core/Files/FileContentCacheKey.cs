namespace Rokat.Client.Core.Files;

public sealed record FileContentCacheKey(
    Uri ServerAddress,
    Guid InstanceId,
    Guid UserId,
    Guid FileId,
    Guid ReferenceId,
    bool Attachment,
    string FileName,
    long Version);
