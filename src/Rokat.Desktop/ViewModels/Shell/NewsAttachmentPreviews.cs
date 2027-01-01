using Avalonia.Threading;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.News;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Validates news card access before and after each asynchronous attachment preview read.</summary>
internal sealed class NewsAttachmentPreviews(NewsFeedClient feed, Func<NewsFeedCard, bool> isCurrent,
    CancellationToken lifetime)
{
    public async Task<ImagePreview.Lease> ReadAsync(NewsFeedCard card,
        FileAttachmentDto attachment, AttachmentPreviewSize? size, CancellationToken cancellationToken)
    {
        if (card.ServerAddress is not { } address || card.ServerInstanceId is not { } instanceId ||
            card.ServerUserId is not { } userId || attachment.AttachmentId is not { } attachmentId ||
            attachment.IsUnavailable)
            throw new InvalidOperationException("The news attachment preview is unavailable.");

        var maximumBytes = AttachmentImageInfo.MayAnimate(attachment)
            ? FilePreviewLimits.MaximumAnimationBytes
            : FilePreviewLimits.MaximumBytes;
        var api = new NewsAttachmentPreviewApi(address, attachmentId,
            (maximum, entityTag, token) =>
            ReadNewsAttachmentPreviewFileAsync(card, attachment, maximum, entityTag, token));
        var key = new ImageFileKey(address, instanceId, userId, attachment.FileId, Preview: true);
        var image = await ClientCache.Shared.ReadImageAsync(key, api, card.PreviewCacheScope, attachmentId,
            attachment: true, maximumBytes, cancellationToken, size,
            requireValidation: true).ConfigureAwait(false);
        try
        {
            await ValidateNewsAttachmentPreviewAsync(card, attachment, cancellationToken).ConfigureAwait(false);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private async Task<ImageFileResponse> ReadNewsAttachmentPreviewFileAsync(NewsFeedCard card, FileAttachmentDto attachment, long maximumBytes, string? entityTag,
        CancellationToken cancellationToken)
    {
        var entry = await Dispatcher.UIThread.InvokeAsync(() => FindNewsAttachmentContext(card, attachment),
            DispatcherPriority.Default, cancellationToken);
        var response = await feed.ReadAttachmentPreviewAsync(entry, attachment.AttachmentId!.Value, maximumBytes,
            entityTag, cancellationToken).ConfigureAwait(false);
        await ValidateNewsAttachmentPreviewAsync(card, attachment, cancellationToken).ConfigureAwait(false);
        return response;
    }

    private async Task ValidateNewsAttachmentPreviewAsync(NewsFeedCard card, FileAttachmentDto attachment,
        CancellationToken cancellationToken)
    {
        await Dispatcher.UIThread.InvokeAsync(() => FindNewsAttachmentContext(card, attachment),
            DispatcherPriority.Default, cancellationToken);
    }

    private ServerContextEntry FindNewsAttachmentContext(NewsFeedCard card, FileAttachmentDto attachment)
    {
        if (lifetime.IsCancellationRequested || !isCurrent(card) ||
            card.ServerEntry is not { } entry ||
            !card.Attachments.Any(item => item.Attachment.AttachmentId == attachment.AttachmentId &&
                                          item.Attachment.FileId == attachment.FileId))
            throw new OperationCanceledException(lifetime);

        return entry;
    }

    /// <summary>Allows the image cache to read only the requested attachment preview.</summary>
    private sealed class NewsAttachmentPreviewApi(Uri expectedAddress, Guid expectedAttachmentId,
        Func<long, string?, CancellationToken, Task<ImageFileResponse>> read) : IImageFileApi
    {
        public Task<ImageFileResponse> ReadImageFileAsync(Uri serverAddress, string accessToken, Guid id,
            bool attachment, bool preview, long maximumBytes, string? entityTag,
            CancellationToken cancellationToken)
        {
            if (serverAddress != expectedAddress || id != expectedAttachmentId || !attachment || !preview)
                throw new InvalidOperationException("The news feed only reads attachment previews.");

            return read(maximumBytes, entityTag, cancellationToken);
        }
    }
}
