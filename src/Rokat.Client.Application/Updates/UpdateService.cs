using Rokat.Client.Core.Updates;
using Rokat.Client.Transport.Http;

namespace Rokat.Client.Application.Updates;

public interface IUpdateInstaller
{
    bool IsAvailable { get; }
    bool IsInUse { get; }
    InstalledUpdateState ReadStatus();
    Task StageAsync(DownloadedRelease package, bool retry, CancellationToken token);
    void Apply();
    Task VerifyPreviousAsync(string version, CancellationToken token);
    void RestorePrevious(string version);
}

public sealed record UpdateCheck(StableRelease? Release, ReleaseCheckFailure Failure);

/// <summary>Checks client releases and hands a verified complete client package to the platform installer.</summary>
public sealed class UpdateService(GitHubReleaseSource client, IUpdateInstaller installer,
    string downloadDirectory) : IDisposable
{
    private readonly GitHubReleaseSource _client = client.Product == ReleaseProduct.WindowsClient
        ? client : throw new ArgumentException("A Windows client release source is required.", nameof(client));
    private readonly UpdateDownloads _downloads = new(downloadDirectory);
    public IUpdateInstaller Installer { get; } = installer;

    public async Task<UpdateCheck> CheckAsync(bool refresh, CancellationToken token)
    {
        var result = await _client.ReadCheckAsync(token, refresh).ConfigureAwait(false);
        return new UpdateCheck(result.Release, result.Failure);
    }

    internal async Task PrepareAsync(StableRelease release, bool retry, IProgress<int> progress,
        Func<Task> beginStaging,
        CancellationToken token)
    {
        if (!Installer.IsAvailable || !release.IsNewerThan(ClientBuild.Version))
            throw new InvalidOperationException("The selected release cannot be installed here.");
        token.ThrowIfCancellationRequested();
        await _downloads.RunAsync(release.Manifest.Assets.Single().Name, async directory =>
        {
            var package = await _client.DownloadAsync(release, directory, progress, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await beginStaging().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            await Installer.StageAsync(package, retry, token).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _client.Dispose();
    }
}
