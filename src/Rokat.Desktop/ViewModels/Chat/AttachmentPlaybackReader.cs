using Avalonia.Threading;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Files;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Owns authorized range streams and staged text reads across credential renewal.</summary>
internal sealed class AttachmentPlaybackReader(IFilePlaybackApi playback, IFileContentApi content,
    ChatReadContext context, Func<Guid?> getChannel,
    Func<FileAttachmentDto, Guid?, bool, bool> canRead)
{
    public async Task<AudioPreview> ReadAttachmentAudioAsync(FileAttachmentDto attachment, CancellationToken token)
    {
        var channel = getChannel();
        if (attachment.AttachmentId is not { } id ||
            !FileContentKinds.IsAudio(attachment.FileName, attachment.ContentType) || !canRead(attachment, channel, false))
            throw new OperationCanceledException(token);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, context.Lifetime, context.Selection);
        var key = new FileContentCacheKey(context.Address, context.InstanceId, context.UserId, attachment.FileId, id,
            true, attachment.FileName, attachment.Size);
        return await AudioPreviewReader.ReadAsync(key, attachment.Size, playback,
            () => canRead(attachment, channel, false) ? context.AccessToken : throw new OperationCanceledException(),
            linked.Token);
    }

    public Task<Stream> OpenAttachmentVideoAsync(FileAttachmentDto attachment, CancellationToken cancellationToken)
    {
        if (!(FileContentKinds.IsVideo(attachment.FileName, attachment.ContentType) ||
              FileContentKinds.IsAudio(attachment.FileName, attachment.ContentType)))
            throw new InvalidOperationException("Video access is unavailable.");
        var channelId = getChannel();

        return Task.FromResult<Stream>(new FilePlaybackStream(attachment.Size, ReadAsync, cancellationToken,
            context.Lifetime));

        async Task<int> ReadAsync(long offset, Memory<byte> destination, CancellationToken token)
        {
            var access = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                token.ThrowIfCancellationRequested();
                if (attachment.AttachmentId is not { } id || !canRead(attachment, channelId, true))
                    throw new OperationCanceledException(token);
                return (Id: id, Token: context.AccessToken);
            }, DispatcherPriority.Default, token);
            return await playback.ReadFileRangeAsync(context.Address, access.Token, access.Id, true, attachment.Size, offset,
                destination, token).ConfigureAwait(false);
        }
    }

    public async Task ReadAttachmentContentAsync(FileAttachmentDto attachment, int? lines, Stream destination,
        CancellationToken cancellationToken)
    {
        var channel = await Dispatcher.UIThread.InvokeAsync(() =>
                (Id: getChannel(), Cancellation: context.Selection),
            DispatcherPriority.Default, cancellationToken);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, context.Lifetime,
            channel.Cancellation);

        while (true)
        {
            var accessToken = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                RequireCurrent();
                return context.AccessToken;
            }, DispatcherPriority.Default, linked.Token);
            // Excerpts have a strict size budget. Stage them so a retired credential
            // cannot leave partial bytes in the caller's stream before a retry.
            using var excerpt = lines.HasValue ? new MemoryStream() : null;
            try
            {
                if (lines is { } count)
                {
                    var key = new FileContentCacheKey(context.Address, context.InstanceId, context.UserId,
                        attachment.FileId, attachment.AttachmentId!.Value, true, attachment.FileName, attachment.Size);
                    await ClientCache.Shared.WriteContentAsync(key, content, accessToken, count, excerpt!, linked.Token)
                        .ConfigureAwait(false);
                }
                else
                {
                    await content.ReadFileContentAsync(context.Address, accessToken, attachment.AttachmentId!.Value, true,
                        null, destination, linked.Token).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException && lines.HasValue)
            {
                var renewed = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    RequireCurrent();
                    return accessToken != context.AccessToken;
                }, DispatcherPriority.Default, linked.Token);
                if (!renewed) throw;
                continue;
            }

            await Dispatcher.UIThread.InvokeAsync(RequireCurrent, DispatcherPriority.Default, linked.Token);
            if (excerpt is null) return;

            excerpt.Position = 0;
            await excerpt.CopyToAsync(destination, linked.Token).ConfigureAwait(false);

            return;
        }

        void RequireCurrent()
        {
            linked.Token.ThrowIfCancellationRequested();
            if (attachment.AttachmentId is null || !canRead(attachment, channel.Id, false))
                throw new OperationCanceledException(linked.Token);
        }
    }

}
