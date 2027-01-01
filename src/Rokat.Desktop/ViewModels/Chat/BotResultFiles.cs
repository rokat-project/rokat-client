using Avalonia.Threading;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Files;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Reads private result files while their originating channel and actor retain access.</summary>
internal sealed class BotResultFiles(IBotApi api, ChatReadContext context,
    Action<Guid, FileAttachmentDto, bool> require)
{
    private void Require(Guid resultId, FileAttachmentDto attachment, bool requireSelectedChannel = true) =>
        require(resultId, attachment, requireSelectedChannel);

    /// <summary>Downloads a private result while its original channel and attachment remain accessible.</summary>
    public async Task ReadBotMessageFileAsync(Guid resultId, FileAttachmentDto attachment, Stream destination,
        IProgress<long>? progress, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, context.Lifetime);
        await Dispatcher.UIThread.InvokeAsync(() => Require(resultId, attachment, false),
            DispatcherPriority.Default, linked.Token);
        await using var counted = new FileReadCounterStream(destination) { Progress = progress };
        await api.ReadBotMessageFileAsync(context.Address, context.AccessToken, resultId, attachment.FileId,
            false, counted, attachment.Size, linked.Token).ConfigureAwait(false);
        if (counted.WrittenBytes != attachment.Size)
            throw new InvalidDataException("The original download is incomplete.");
        await Dispatcher.UIThread.InvokeAsync(() => Require(resultId, attachment, false),
            DispatcherPriority.Default, linked.Token);
        linked.Token.ThrowIfCancellationRequested();
    }

    public async Task<ImagePreview.Lease> ReadBotMessageImageAsync(Guid resultId, FileAttachmentDto attachment,
        bool preview, CancellationToken ct, AttachmentPreviewSize? size = null)
    {
        Require(resultId, attachment);
        using var linked =
            CancellationTokenSource.CreateLinkedTokenSource(ct, context.Lifetime, context.Selection);
        var key = new ImageFileKey(context.Address, context.InstanceId, context.UserId, attachment.FileId, preview);
        var adapter = new BotMessageImageApi(api, resultId, attachment.FileId);
        var image = await ClientCache.Shared.ReadImageAsync(key, adapter, context.AccessToken, resultId, true,
            preview
                ? FilePreviewLimits.MaximumAnimationBytes
                : Math.Min(attachment.Size, AttachmentImageInfo.MaximumOriginalBytes), linked.Token, size);
        try
        {
            Require(resultId, attachment);
            image.FenceRefresh(token =>
                Dispatcher.UIThread.InvokeAsync(() =>
                {
                    token.ThrowIfCancellationRequested();
                    Require(resultId, attachment);
                }).GetTask(), context.Lifetime, context.Selection);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    public async Task<AudioPreview> ReadBotMessageAudioAsync(Guid resultId, FileAttachmentDto attachment,
        CancellationToken ct)
    {
        Require(resultId, attachment);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, context.Lifetime, context.Selection);
        var key = new FileContentCacheKey(context.Address, context.InstanceId, context.UserId, attachment.FileId,
            resultId, true, attachment.FileName, attachment.Size);
        return await AudioPreviewReader.ReadAsync(key, attachment.Size,
            new BotMessagePlaybackApi(api, attachment.FileId), () =>
            {
                Require(resultId, attachment);
                return context.AccessToken;
            }, linked.Token);
    }

    public Task<Stream> OpenBotMessageVideoAsync(Guid resultId, FileAttachmentDto attachment, CancellationToken ct)
    {
        Require(resultId, attachment);

        return Task.FromResult<Stream>(new FilePlaybackStream(attachment.Size, Read, ct,
            context.Selection));

        async Task<int> Read(long offset, Memory<byte> destination, CancellationToken cancellationToken)
        {
            await Dispatcher.UIThread.InvokeAsync(() => Require(resultId, attachment));
            return await api.ReadBotMessageFileRangeAsync(context.Address, context.AccessToken, resultId,
                attachment.FileId, attachment.Size, offset, destination, cancellationToken);
        }
    }

    public async Task ReadBotMessageContentAsync(Guid resultId, FileAttachmentDto attachment, int? lines,
        Stream destination, CancellationToken ct)
    {
        Require(resultId, attachment);
        using var linked =
            CancellationTokenSource.CreateLinkedTokenSource(ct, context.Lifetime, context.Selection);
        await api.ReadBotMessageContentAsync(context.Address, context.AccessToken, resultId, attachment.FileId,
            lines, destination, linked.Token);
        Require(resultId, attachment);
    }

    /// <summary>Uses only the private result route. Its ranges have no validator for persistent reuse.</summary>
    private sealed class BotMessagePlaybackApi(IBotApi api, Guid fileId) : IFilePlaybackApi
    {
        public Task<int> ReadFileRangeAsync(Uri serverAddress, string accessToken, Guid id, bool attachment,
            long totalLength, long offset, Memory<byte> destination, CancellationToken cancellationToken) =>
            api.ReadBotMessageFileRangeAsync(serverAddress, accessToken, id, fileId, totalLength, offset, destination,
                cancellationToken);
    }

    /// <summary>Redirects the shared preview decoder to one private result without accepting a global attachment identity.</summary>
    private sealed class BotMessageImageApi(IBotApi api, Guid resultId, Guid fileId) : IImageFileApi
    {
        public Task<ImageFileResponse> ReadImageFileAsync(Uri serverAddress, string accessToken, Guid id,
            bool attachment,
            bool preview, long maximumBytes, string? entityTag, CancellationToken cancellationToken)
        {
            return api.ReadBotMessageImageAsync(serverAddress, accessToken, resultId, fileId, preview, maximumBytes,
                entityTag, cancellationToken);
        }
    }
}
