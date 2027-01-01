namespace Rokat.Client.Core.Transport;

/// <summary>Reads message link metadata and bounded images through the authenticated Rokat server.</summary>
public interface ILinkPreviewApi
{
    Task<IReadOnlyList<LinkPreviewDto>> GetMessageLinkPreviewsAsync(Uri serverAddress, string accessToken,
        Guid channelId, Guid messageId, CancellationToken cancellationToken = default);

    Task<byte[]?> ReadMessageLinkPreviewImageAsync(Uri serverAddress, string accessToken,
        Guid channelId, Guid messageId, int index, string url, CancellationToken cancellationToken = default);
}
