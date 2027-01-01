using Avalonia.Threading;
using Rokat.Client.Core.Files;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Fences forum list thumbnails by the current parent permissions and visible page.</summary>
public sealed partial class TextChatViewModel
{
    public AttachmentImageReader ReadForumThumbnail { get; }

    private async Task<ImagePreview.Lease> ReadForumThumbnailAsync(FileAttachmentDto attachment, bool _,
        CancellationToken token, AttachmentPreviewSize? size = null)
    {
        var api = _apis.Images;
        if (attachment.AttachmentId is not { } id)
            throw new InvalidOperationException();
        var forumId = Guid.Empty;
        var access = string.Empty;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            RequireAccess();
            forumId = SelectedSummary!.Id;
            access = _featureAccessToken;
        });
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetimeToken);
        var key = new ImageFileKey(ServerAddress, SessionContext.InstanceId, UserId, attachment.FileId, true);
        var image = await ClientCache.Shared.ReadImageAsync(key, api, access, id, true,
            FilePreviewLimits.MaximumAnimationBytes, linked.Token, size).ConfigureAwait(false);
        try
        {
            await ValidateAsync(linked.Token).ConfigureAwait(false);
            image.FenceRefresh(ValidateAsync, _lifetimeToken, token);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }

        void RequireAccess()
        {
            token.ThrowIfCancellationRequested();
            if (!IsForumList || SelectedSummary is not { CanRead: true } selected ||
                !_coordinator.IsChannelReadable(selected.Id) ||
                !selected.Permissions.HasFlag(ChannelPermission.ReadForumHistory) ||
                ForumPosts.All(row => !(row.Thumbnail?.AttachmentId == id))) throw new OperationCanceledException(token);
        }

        Task ValidateAsync(CancellationToken ct)
        {
            return Dispatcher.UIThread.InvokeAsync(() =>
            {
                ct.ThrowIfCancellationRequested();
                RequireAccess();
                if (SelectedSummary?.Id != forumId) throw new OperationCanceledException(ct);
            }, DispatcherPriority.Default, ct).GetTask();
        }
    }
}
