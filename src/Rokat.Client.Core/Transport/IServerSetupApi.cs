namespace Rokat.Client.Core.Transport;

public interface IServerSetupApi
{
    Task<ServerSetupDraftDto> GetServerSetupAsync(Uri address, string accessToken, CancellationToken cancellationToken);

    Task<ServerSetupDraftDto> SaveServerSetupAsync(Uri address, string accessToken,
        SaveServerSetupDraftRequest draft, CancellationToken cancellationToken);

    Task<CompleteServerSetupResponse> CompleteServerSetupAsync(Uri address, string accessToken, long revision,
        CancellationToken cancellationToken);

    Task<ServerSetupDraftDto> UploadServerSetupImageAsync(Uri address, string accessToken, string kind,
        string filePath, long revision, CancellationToken cancellationToken);

    Task<ServerSetupDraftDto> RemoveServerSetupImageAsync(Uri address, string accessToken, string kind, long revision,
        CancellationToken cancellationToken);

    Task<Stream?> GetServerSetupImageAsync(Uri address, string accessToken, string path,
        CancellationToken cancellationToken);

    Task<ProfileCropDto> GetServerSetupImageCropAsync(Uri address, string accessToken, string kind,
        CancellationToken cancellationToken);

    Task<ServerSetupDraftDto> SaveServerSetupImageCropAsync(Uri address, string accessToken, string kind,
        ProfileCropDto crop, long revision, CancellationToken cancellationToken);
}
