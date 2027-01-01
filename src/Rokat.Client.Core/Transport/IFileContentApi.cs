namespace Rokat.Client.Core.Transport;

/// <summary>Copies authenticated UTF-8 file text or archive structure into a caller-owned destination.</summary>
public interface IFileContentApi
{
    Task ReadFileContentAsync(Uri serverAddress, string accessToken, Guid id, bool attachment,
        int? maximumLines, Stream destination, CancellationToken cancellationToken);
}
