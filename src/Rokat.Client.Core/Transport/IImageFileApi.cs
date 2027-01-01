using Rokat.Client.Core.Files;

namespace Rokat.Client.Core.Transport;

/// <summary>Revalidates image content and authorization before cached bytes can be reused.</summary>
public interface IImageFileApi
{
    Task<ImageFileResponse> ReadImageFileAsync(Uri serverAddress, string accessToken, Guid id, bool attachment,
        bool preview, long maximumBytes, string? entityTag, CancellationToken cancellationToken);
}
