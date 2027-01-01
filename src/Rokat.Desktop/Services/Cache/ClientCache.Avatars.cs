using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.Services.Cache;

/// <summary>Loads versioned avatars through the common queue and retires their UI references before releasing shared memory.</summary>
public sealed partial class ClientCache
{
    private static string AvatarKey(ServerContext context, Guid scope, Guid userId, long version)
    {
        return "avatar:" +
               ImageFileCache.Hash(
                   $"{context.ServerAddress.AbsoluteUri}|{context.InstanceId:D}|{context.UserId:D}|{scope:D}|{userId:D}|{version}");
    }

    public void TouchAvatar(ServerContext context, Guid scope, Guid userId, long version)
    {
        _ = Find<CachedAvatar>(AvatarKey(context, scope, userId, version));
    }

    public async Task<bool> BindAvatarAsync(ServerContext context, Guid scope, string accessToken, Guid userId,
        long version,
        IProfileApi api, Profiles.AvatarImageItem presentation, Func<bool> isCurrent, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, LifetimeToken());
        token = lifetime.Token;
        var id = AvatarKey(context, scope, userId, version);
        var avatar = Find<CachedAvatar>(id) ?? await LoadSharedAsync<CachedAvatar?>(id, async readToken =>
        {
            if (Find<CachedAvatar>(id) is { } resident) return resident;
            var content = await api.GetAvatarAsync(context.ServerAddress, accessToken, userId, version, readToken)
                .ConfigureAwait(false);
            if (content is null) return null;
            await _decodeGate.WaitAsync(readToken).ConfigureAwait(false);
            try
            {
                AvatarImageProcessor.PreparedImage source;
                try
                {
                    source = await Task.Run(() => new AvatarImageProcessor.PreparedImage(content.Bytes), readToken)
                        .ConfigureAwait(false);
                }
                catch (Exception exception) when (IsProfileDecodeFailure(exception, readToken))
                {
                    ReportProfileDecodeFailure(exception, "AvatarPrepare");
                    throw;
                }

                // The source bitmap and its resized result coexist until decoding returns.
                var budget =
                    await ReserveAsync(
                        source.SourceBytes +
                        (long)AvatarConstants.MaximumDimension * AvatarConstants.MaximumDimension * 4 +
                        content.Bytes.Length + 512, readToken).ConfigureAwait(false);
                Bitmap? image = null;
                try
                {
                    try
                    {
                        image = await AvatarImageProcessor.DecodeAsync(source, readToken).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (IsProfileDecodeFailure(exception, readToken))
                    {
                        ReportProfileDecodeFailure(exception, "AvatarDecode");
                        throw;
                    }

                    budget.ShrinkTo((long)image.PixelSize.Width * image.PixelSize.Height * 4 +
                                    content.Bytes.Length + 512);
                    var cached = new CachedAvatar(image, content, budget);
                    Publish(id, cached, () => true, cached.ReleaseAsync, readToken);
                    image = null;
                    return cached;
                }
                catch
                {
                    image?.Dispose();
                    budget.Dispose();
                    throw;
                }
            }
            finally
            {
                _decodeGate.Release();
            }
        }, token).ConfigureAwait(false);
        if (avatar is null) return false;
        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            if (!isCurrent()) throw new OperationCanceledException(token);
            lock (_gate)
            {
                if (!ReferenceEquals(Find<CachedAvatar>(id), avatar)) return false;
                avatar.Attach(presentation);
                return true;
            }
        }, DispatcherPriority.Default, token);
    }

    /// <summary>Owns an avatar bitmap; presentations borrow it and are detached on the UI thread before eviction.</summary>
    private sealed class CachedAvatar(Bitmap image, ProfileAvatarContent content, Reservation budget)
    {
        private readonly List<WeakReference<Profiles.AvatarImageItem>> _presentations = [];

        public void Attach(Profiles.AvatarImageItem item)
        {
            _presentations.RemoveAll(reference => !reference.TryGetTarget(out _));
            if (!_presentations.Any(reference =>
                    reference.TryGetTarget(out var target) && ReferenceEquals(target, item)))
                _presentations.Add(new WeakReference<Profiles.AvatarImageItem>(item));
            item.SetImage(image);
            item.SetContent(content);
        }

        public async Task ReleaseAsync()
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                try
                {
                    foreach (var reference in _presentations)
                        if (reference.TryGetTarget(out var target))
                            target.Evict(image);
                }
                finally
                {
                    _presentations.Clear();
                    try
                    {
                        image.Dispose();
                    }
                    finally
                    {
                        budget.Dispose();
                    }
                }
            }, DispatcherPriority.Background);
        }
    }
}
