using Avalonia.Threading;
using Rokat.Client.Core.Files;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Fences cached attachment images by current access and retries credential rotation without discarding visible previews.</summary>
public sealed partial class TextChatViewModel
{
    public AttachmentImageReader ReadAttachmentImage { get; }

    private async Task<ImagePreview.Lease> ReadAttachmentImageAsync(FileAttachmentDto attachment, bool preview,
        CancellationToken cancellationToken, AttachmentPreviewSize? size = null)
    {
        preview |= attachment.IsAnimated || AttachmentImageInfo.IsGif(attachment);

        (Guid Channel, long Version, string Token, CancellationToken Cancellation) CaptureAccess()
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequireImageAccess(attachment);
            return (Channel: SelectedSummary!.Id, Version: _featureVersion, Token: _featureAccessToken,
                Cancellation: FeatureLoadToken);
        }

        var api = _apis.Images;
        if (!preview && attachment.Size > AttachmentImageInfo.MaximumOriginalBytes)
            throw new InvalidDataException("The image exceeds the viewer memory budget.");
        var key = new ImageFileKey(ServerAddress, SessionContext.InstanceId, UserId, attachment.FileId, preview);
        while (true)
        {
            var access = Dispatcher.UIThread.CheckAccess()
                ? CaptureAccess()
                : await Dispatcher.UIThread.InvokeAsync(CaptureAccess, DispatcherPriority.Default, cancellationToken);
            using var linked =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken, access.Cancellation);

            ImagePreview.Lease? image = null;
            try
            {
                image = await ClientCache.Shared.ReadImageAsync(key, api, access.Token, attachment.AttachmentId!.Value,
                        true,
                        preview ? FilePreviewLimits.MaximumAnimationBytes : attachment.Size, linked.Token, size)
                    .ConfigureAwait(false);
                await ValidateAsync(linked.Token).ConfigureAwait(false);
                if (image.Refresh is { } refresh)
                    image.Refresh = async token =>
                    {
                        if (await CredentialChangedAsync(token).ConfigureAwait(false))
                            return await ReadAttachmentImageAsync(attachment, preview, token, size)
                                .ConfigureAwait(false);
                        try
                        {
                            return await refresh(token).ConfigureAwait(false);
                        }
                        catch (Exception exception) when (exception is not OutOfMemoryException)
                        {
                            if (!await CredentialChangedAsync(token).ConfigureAwait(false)) throw;
                            return await ReadAttachmentImageAsync(attachment, preview, token, size)
                                .ConfigureAwait(false);
                        }
                    };

                image.FenceRefresh(ValidateAsync, _lifetimeToken, access.Cancellation);
                return image;
            }
            catch (Exception exception)
            {
                image?.Dispose();
                if (exception is OutOfMemoryException) throw;
                // Only a renewed token within the same authorized scope can retry.
                // Channel changes, cancellation and revoked permissions still fail immediately.
                if (!await CredentialChangedAsync(linked.Token).ConfigureAwait(false)) throw;
            }
            continue;

            Task ValidateAsync(CancellationToken token)
            {
                if (!Dispatcher.UIThread.CheckAccess())
                    return Dispatcher.UIThread.InvokeAsync(Validate, DispatcherPriority.Default, token).GetTask();

                Validate();
                return Task.CompletedTask;

                void Validate()
                {
                    token.ThrowIfCancellationRequested();
                    RequireImageAccess(attachment);
                    if (SelectedSummary?.Id != access.Channel || _featureVersion != access.Version)
                        throw new OperationCanceledException(token);
                }
            }

            async Task<bool> CredentialChangedAsync(CancellationToken token)
            {
                await ValidateAsync(token).ConfigureAwait(false);
                return await Dispatcher.UIThread.InvokeAsync(() => _featureAccessToken != access.Token,
                    DispatcherPriority.Default, token);
            }
        }
    }

    private void RequireImageAccess(FileAttachmentDto attachment)
    {
        if (_lifetimeToken.IsCancellationRequested || !CanDownloadAttachments || attachment.IsUnavailable ||
            attachment.AttachmentId is null || SelectedSummary is not { } channel ||
            !(_coordinator.GetMessages(channel.Id).Any(message => !message.IsDeleted &&
                                                                  message.ChannelId == channel.Id &&
                                                                  (Contains(message.Attachments) ||
                                                                   (message.ReplyPreview is
                                                                   {
                                                                       IsDeleted: false, IsUnavailable: false
                                                                   } reply && Contains(reply.Attachments)))) ||
              Pins.Messages.Any(pin => !pin.Message.IsDeleted && pin.Message.ChannelId == channel.Id &&
                                       Contains(pin.Message.Attachments))))
            throw new InvalidOperationException("The attachment is no longer available in this conversation.");
        return;

        bool Contains(IReadOnlyList<FileAttachmentDto>? files)
        {
            return files?.Any(item =>
                item.AttachmentId == attachment.AttachmentId && item.FileId == attachment.FileId &&
                item.Size == attachment.Size && !item.IsUnavailable) == true;
        }
    }
}
