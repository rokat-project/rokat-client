namespace Rokat.Desktop.Services.Images;

/// <summary>Provides link metadata and images within the same message access scope.</summary>
public interface ILinkPreviewSource
{
    Task<IReadOnlyList<LinkPreviewDto>> ReadLinkPreviewsAsync(MessageDto message, CancellationToken cancellationToken);

    Task<byte[]?> ReadLinkPreviewImageAsync(MessageDto message, int index, string url,
        CancellationToken cancellationToken);
}
