using Avalonia.Threading;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Files;

namespace Rokat.Desktop.ViewModels.Files;

/// <summary>Reads catalog videos by publication identity, keeping catalog permissions separate from private attachments.</summary>
public sealed partial class FileCatalogViewModel
{
    public Func<CatalogFileDto, CancellationToken, Task<AudioPreview>> ReadAudio { get; }

    private async Task<AudioPreview> ReadCatalogAudioAsync(CatalogFileDto file, CancellationToken token)
    {
        if (_api is not IFilePlaybackApi api || !file.IsAudio() || !CanReadCatalogFile(file, AccessRevision))
            throw new OperationCanceledException(token);
        var revision = AccessRevision;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token, _catalogAccess.Token);
        var key = new FileContentCacheKey(Address, _context.InstanceId, _context.UserId, file.FileId,
            file.CatalogFileId, false, file.DisplayName, file.Version);
        return await AudioPreviewReader.ReadAsync(key, file.Size, api, () => CanReadCatalogFile(file, revision)
            ? Token : throw new OperationCanceledException(), linked.Token);
    }

    public Task<Stream> OpenVideoAsync(CatalogFileDto file, CancellationToken cancellationToken)
    {
        if (_api is not IFilePlaybackApi api || !CanReadCatalogFile(file, AccessRevision) ||
            !(file.IsVideo() || file.IsAudio()))
            throw new InvalidOperationException("The catalog video is unavailable.");
        var revision = AccessRevision;

        return Task.FromResult<Stream>(new FilePlaybackStream(file.Size, ReadAsync, cancellationToken, _lifetime.Token,
            _catalogAccess.Token));

        async Task<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken token)
        {
            var accessToken = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                return !CanReadCatalogFile(file, revision) ? throw new OperationCanceledException(token) : Token;
            }, DispatcherPriority.Default, token);
            return await api
                .ReadFileRangeAsync(Address, accessToken, file.CatalogFileId, false, file.Size, offset, destination,
                    token).ConfigureAwait(false);
        }
    }

    public async Task ReadCatalogContentAsync(CatalogFileDto file, int? lines, Stream destination,
        CancellationToken token)
    {
        if (_api is not IFileContentApi api || !CanReadCatalogFile(file, AccessRevision))
            throw new InvalidOperationException("The catalog file is unavailable.");
        var revision = AccessRevision;
        using var linked =
            CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token, _catalogAccess.Token);
        var accessToken = Token;
        if (lines is { } count)
        {
            var key = new FileContentCacheKey(Address, _context.InstanceId, _context.UserId, file.FileId,
                file.CatalogFileId, false, file.DisplayName, file.Version);
            await ClientCache.Shared.WriteContentAsync(key, api, accessToken, count, destination, linked.Token);
        }
        else
        {
            await api.ReadFileContentAsync(Address, accessToken, file.CatalogFileId, false, null, destination,
                linked.Token);
        }

        linked.Token.ThrowIfCancellationRequested();
        if (!CanReadCatalogFile(file, revision))
            throw new OperationCanceledException(linked.Token);
    }
}
