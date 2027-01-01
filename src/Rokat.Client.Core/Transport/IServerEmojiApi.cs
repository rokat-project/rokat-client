namespace Rokat.Client.Core.Transport;

public interface IServerEmojiApi
{
    Task<ServerEmojiCatalogDto> GetServerEmojisAsync(Uri server, string token,
        CancellationToken cancellationToken = default);

    Task<ServerEmojiDto> UploadServerEmojiAsync(Uri server, string token, UploadServerEmojiRequest request,
        CancellationToken cancellationToken = default);

    Task DeleteServerEmojiAsync(Uri server, string token, Guid id, DeleteServerEmojiRequest request,
        CancellationToken cancellationToken = default);

    Task<ServerEmojiDto> RenameServerEmojiAsync(Uri server, string token, Guid id, RenameServerEmojiRequest request,
        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    Task<byte[]> ReadServerEmojiAsync(Uri server, string token, Guid id, CancellationToken cancellationToken = default);
}
