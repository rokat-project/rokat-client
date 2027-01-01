namespace Rokat.Client.Core.Transport;

/// <summary>A zero-length prefix indicates that the authorized original still has the requested entity tag.</summary>
public readonly record struct FilePrefixResponse(int Count, string? EntityTag);

/// <summary>Reads bounded authenticated original-file ranges without exposing credentials to a media engine.</summary>
public interface IFilePlaybackApi
{
    /// <summary>Fills caller-owned memory; its owner retains it until this operation has completed.</summary>
    Task<int> ReadFileRangeAsync(Uri serverAddress, string accessToken, Guid id, bool attachment,
        long totalLength, long offset, Memory<byte> destination, CancellationToken cancellationToken);
}

/// <summary>Revalidates an authorized original before a client reuses its persistent preview.</summary>
public interface IConditionalFilePlaybackApi : IFilePlaybackApi
{
    Task<FilePrefixResponse> ReadFilePrefixAsync(Uri serverAddress, string accessToken, Guid id, bool attachment,
        long totalLength, Memory<byte> destination, string? entityTag, CancellationToken cancellationToken);
}
