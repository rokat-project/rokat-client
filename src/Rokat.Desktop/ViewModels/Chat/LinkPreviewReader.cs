using Avalonia.Threading;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Limits concurrent preview reads and retries only while the message remains authorized.</summary>
internal sealed class LinkPreviewReader(ILinkPreviewApi api, ChatReadContext context,
    Action<MessageDto> requireAccess) : ILinkPreviewSource
{
    private readonly SemaphoreSlim _requests = new(4);

    public Task<IReadOnlyList<LinkPreviewDto>> ReadLinkPreviewsAsync(MessageDto message,
        CancellationToken cancellationToken)
    {
        return ReadAsync(message, (previewApi, token, cancellation) =>
                ClientCache.Shared.ReadLinkPreviewAsync(LinkCacheScope(message, token, "metadata"),
                    ct => previewApi.GetMessageLinkPreviewsAsync(context.Address, token, message.ChannelId, message.MessageId,
                        ct),
                    previews => previews.Sum(x => 128L + 2L *
                        (x.Url.Length + (x.SiteName?.Length ?? 0) + (x.Title?.Length ?? 0) +
                         (x.Description?.Length ?? 0))),
                    cancellation),
            cancellationToken);
    }

    public Task<byte[]?> ReadLinkPreviewImageAsync(MessageDto message, int index, string url,
        CancellationToken cancellationToken)
    {
        return ReadAsync(message, (previewApi, token, cancellation) =>
            ClientCache.Shared.ReadLinkPreviewAsync(LinkCacheScope(message, token, $"image:{index}:{url}"),
                ct => previewApi.ReadMessageLinkPreviewImageAsync(context.Address, token, message.ChannelId, message.MessageId,
                    index, url, ct), bytes => bytes?.LongLength ?? 0, cancellation), cancellationToken);
    }

    private string LinkCacheScope(MessageDto message, string token, string part)
    {
        return $"{context.Address.AbsoluteUri}|{context.InstanceId:D}|{context.UserId:D}|{token}|" +
               $"{message.ChannelId:D}|{message.MessageId:D}|{message.Version}|" +
               $"{ImageFileCache.Hash(message.Content ?? string.Empty)}|{part}";
    }

    private async Task<T> ReadAsync<T>(MessageDto message,
        Func<ILinkPreviewApi, string, CancellationToken, Task<T>> read, CancellationToken cancellationToken)
    {

        void RequireAccess()
        {
            cancellationToken.ThrowIfCancellationRequested();
            requireAccess(message);
        }
        while (true)
        {
            var accessToken = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                RequireAccess();
                return context.AccessToken;
            }, DispatcherPriority.Default, cancellationToken);
            // Polls, pins and channel settings can renew their feature scope while this
            // exact message remains readable. The visible control owns preview cancellation.
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, context.Lifetime);

            await _requests.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                var result = await read(api, accessToken, linked.Token).ConfigureAwait(false);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    linked.Token.ThrowIfCancellationRequested();
                    RequireAccess();
                }, DispatcherPriority.Default, linked.Token);
                return result;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                var renewed = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    linked.Token.ThrowIfCancellationRequested();
                    RequireAccess();
                    return context.AccessToken != accessToken;
                }, DispatcherPriority.Default, linked.Token);
                if (!renewed) throw;
            }
            finally
            {
                _requests.Release();
            }
        }
    }
}
