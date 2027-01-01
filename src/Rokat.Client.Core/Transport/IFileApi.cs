namespace Rokat.Client.Core.Transport;

/// <summary>Provides authenticated file metadata operations and resumable Tus transport.</summary>
public interface IFileApi
{
    Task<FileUploadPolicyDto> GetUploadPolicyAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<FileUploadIntentDto> CreateUploadAsync(Uri serverAddress, string accessToken, CreateFileUploadRequest request,
        CancellationToken cancellationToken = default);

    Task<FileUploadStatusDto> GetUploadStatusAsync(Uri serverAddress, string accessToken, Guid uploadId,
        CancellationToken cancellationToken = default);

    Task<Uri> CreateTusUploadAsync(Uri tusEndpoint, string accessToken, Guid uploadId, string fileName,
        string? contentType, long length, CancellationToken cancellationToken = default);

    Task<long> GetTusOffsetAsync(Uri tusEndpoint, string accessToken, CancellationToken cancellationToken = default);

    Task<long> UploadChunkAsync(Uri tusEndpoint, string accessToken, Stream content, long offset, long totalLength,
        CancellationToken cancellationToken = default);

    Task CancelUploadIntentAsync(Uri serverAddress, string accessToken, Guid uploadId,
        CancellationToken cancellationToken = default);

    Task<FileCatalogResponse> GetCatalogAsync(Uri serverAddress, string accessToken, Guid? folderId = null,
        string? cursor = null, CancellationToken cancellationToken = default);

    Task<CatalogFileDto> PublishCatalogFileAsync(Uri serverAddress, string accessToken,
        PublishCatalogFileRequest request, CancellationToken cancellationToken = default);

    Task<FileFolderDto> CreateFolderAsync(Uri serverAddress, string accessToken, CreateFileFolderRequest request,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FileFolderDto>> GetFoldersAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<FileFolderDto> UpdateFolderAsync(Uri serverAddress, string accessToken, Guid folderId,
        UpdateFileFolderRequest request, CancellationToken cancellationToken = default);

    Task DeleteFolderAsync(Uri serverAddress, string accessToken, Guid folderId, long version,
        CancellationToken cancellationToken = default);

    Task<CatalogFileDto> UpdateCatalogFileAsync(Uri serverAddress, string accessToken, Guid id,
        UpdateCatalogFileRequest request, CancellationToken cancellationToken = default);

    Task DeleteCatalogFileAsync(Uri serverAddress, string accessToken, Guid id,
        CancellationToken cancellationToken = default);

    Task ReadFileAsync(Uri serverAddress, string accessToken, Guid id, bool attachment, bool preview,
        Stream destination, long maximumBytes,
        IProgress<long>? progress = null, CancellationToken cancellationToken = default);
}
