using Avalonia.Media.Imaging;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Services.Images;
using Serilog;

namespace Rokat.Desktop.Services.Cache;

/// <summary>Reuses authorized decoded images and revalidates their disk or resident versions without blanking the display.</summary>
public sealed partial class ClientCache
{
    private long _nextImageRefreshWarning;

    public Task<ImagePreview.Lease> ReadImageAsync(ImageFileKey key, IImageFileApi api, string accessToken,
        Guid referenceId, bool attachment, long maximumBytes, CancellationToken cancellationToken,
        AttachmentPreviewSize? previewSize = null, bool requireValidation = false)
    {
        var storageId = key.StorageId;
        var id = ImageVariantId(storageId, previewSize);
        var scope = ImageFileCache.Hash($"{accessToken}|{attachment}|{referenceId:D}");
        var cached = AcquireCachedImage();
        return cached is not null
            ? Task.FromResult(cached)
            : ReadValidatedImageAsync(key, storageId, id, scope, api, accessToken, referenceId, attachment,
                maximumBytes, previewSize, cancellationToken);

        ImagePreview.Lease? AcquireCachedImage()
        {
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (requireValidation || Find<ImageEntry>(id) is not { } entry || entry.AccessScope != scope)
                    return null;

                var resident = entry.Image.Acquire();
                resident.WasResident = true;
                var generation = _lifetime.Token;
                resident.Refresh = async token =>
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, generation);
                    try
                    {
                        return await ReadValidatedImageAsync(key, storageId, id, scope, api, accessToken,
                            referenceId, attachment, maximumBytes, previewSize, linked.Token).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (CanKeepImage(exception) ||
                                                      (exception is OperationCanceledException &&
                                                       !linked.IsCancellationRequested))
                    {
                        var due = Volatile.Read(ref _nextImageRefreshWarning);
                        var now = Environment.TickCount64;
                        if (now >= due && Interlocked.CompareExchange(ref _nextImageRefreshWarning, now + 60_000, due) == due)
                            Log.Logger.WriteSafeFailure(exception, "RefreshCachedImage", instanceId: key.InstanceId);
                        return null;
                    }
                };
                return resident;
            }
        }
    }

    private async Task<ImagePreview.Lease> ReadValidatedImageAsync(ImageFileKey key, string storageId, string id,
        string scope, IImageFileApi api, string accessToken, Guid referenceId, bool attachment, long maximumBytes,
        AttachmentPreviewSize? previewSize, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, LifetimeToken());
        token = linked.Token;
        ImagePreview.Lease? resident = null;
        ImageMemoryValidator? validator = null;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (Find<ImageEntry>(id) is { EntityTag: { } tag } entry)
            {
                resident = entry.Image.Acquire();
                validator = new ImageMemoryValidator(tag, entry.Digest);
            }
        }

        try
        {
            CachedImageFile file;
            try
            {
                var request = "image-read:" +
                              ImageFileCache.Hash($"{storageId}|{scope}|{maximumBytes}|{validator?.EntityTag}");
                file = await LoadSharedAsync(request, readToken => _files.ReadAsync(key, maximumBytes,
                    (tag, ct) => api.ReadImageFileAsync(key.ServerAddress, accessToken, referenceId, attachment,
                        key.Preview, maximumBytes, tag, ct), readToken, validator), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (HttpRequestException exception) when (exception.StatusCode is null ||
                                                         (int)exception.StatusCode >= 500)
            {
                throw;
            }
            catch (AppApiException exception) when (exception.StatusCode >= 500 ||
                                                    exception.Code is AppApiError.Unreachable or AppApiError.Timeout)
            {
                throw;
            }
            catch
            {
                RemoveImageVariants(storageId);
                throw;
            }

            token.ThrowIfCancellationRequested();
            if (file.Content is null)
            {
                if (resident is null || validator?.Digest != file.Digest)
                    throw new InvalidDataException("The validated image is no longer resident.");
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (Find<ImageEntry>(id) is { } entry && entry.Digest == file.Digest) entry.AccessScope = scope;
                    var result = resident;
                    resident = null;
                    return result;
                }
            }

            resident?.Dispose();
            resident = null;
            return await DecodeImageAsync(key.Preview, storageId, file, id, scope, previewSize, token)
                .ConfigureAwait(false);
        }
        finally
        {
            resident?.Dispose();
        }
    }

    private async Task<ImagePreview.Lease> DecodeImageAsync(bool thumbnail, string storageId, CachedImageFile file,
        string id, string scope, AttachmentPreviewSize? previewSize, CancellationToken token)
    {
        var content = file.Content ?? throw new InvalidDataException("The image response contains no bytes to decode.");
        await _decodeGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (Find<ImageEntry>(id) is { } existing)
                {
                    if (file.CanRetain && existing.Digest == file.Digest)
                    {
                        existing.EntityTag = file.EntityTag;
                        existing.AccessScope = scope;
                        return existing.Image.Acquire();
                    }

                    Remove(id);
                }

                RemoveImageVariants(storageId, entry => entry.Digest != file.Digest || !file.CanRetain);
            }

            var metadata = await Task.Run(() => AttachmentImageInfo.Inspect(content, thumbnail), token)
                .ConfigureAwait(false);
            var target = previewSize?.Fit(metadata.Size) ?? metadata.Size;
            // Avalonia's proportional decode truncates the other axis; very thin images may have to stay at source size.
            if ((target.Width >= target.Height && (long)target.Width * metadata.Size.Height < metadata.Size.Width) ||
                (target.Height > target.Width && (long)target.Height * metadata.Size.Width < metadata.Size.Height))
                target = metadata.Size;
            var animation = metadata.Animation?.WithDisplaySize(target);
            var bytes = checked((long)target.Width * target.Height * 4 + (animation?.EncodedBytes ?? 0) + 512);
            var budget = await ReserveAsync(bytes, token).ConfigureAwait(false);
            Bitmap? bitmap = null;
            ImagePreview? image = null;
            ImagePreview.Lease? lease = null;
            try
            {
                bitmap = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    using var stream = new MemoryStream(content, false);
                    if (target == metadata.Size) return new Bitmap(stream);
                    return target.Width >= target.Height
                        ? Bitmap.DecodeToWidth(stream, target.Width)
                        : Bitmap.DecodeToHeight(stream, target.Height);
                }, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    image = new ImagePreview(bitmap, budget.Dispose, animation, () => OnImageVariantIdle(storageId),
                        metadata.Size);
                    bitmap = null;
                    lease = image.Acquire();
                    var retained = image;
                    if (file.CanRetain)
                        Publish(id, new ImageEntry(image, file.Digest, file.EntityTag, scope),
                            () => !retained.HasLeases,
                            () =>
                            {
                                retained.Dispose();
                                return Task.CompletedTask;
                            }, token);
                    else image.Dispose();
                    TrimImageVariants(storageId);
                    var result = lease;
                    lease = null;
                    image = null;
                    return result;
                }
            }
            catch
            {
                lease?.Dispose();
                image?.Dispose();
                bitmap?.Dispose();
                budget.Dispose();
                throw;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException
                                              and not CacheBudgetException)
        {
            RemoveImageVariants(storageId);
            await _files.RemoveAsync(storageId).ConfigureAwait(false);
            throw;
        }
        finally
        {
            _decodeGate.Release();
        }
    }

    private static string ImageVariantId(string storageId, AttachmentPreviewSize? size)
    {
        return size is { } target
            ? $"image:{storageId}:{target.Viewport.Width}:{target.Viewport.Height}:{target.Fill}"
            : $"image:{storageId}:original";
    }

    private void RemoveImageVariants(string storageId, Predicate<ImageEntry>? remove = null)
    {
        lock (_gate)
        {
            var prefix = $"image:{storageId}:";
            var expired = _memory.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal) &&
                                                (remove is null || remove((ImageEntry)pair.Value.Value)))
                .Select(pair => pair.Key).ToArray();
            foreach (var id in expired)
                Remove(id);
        }
    }

    private void OnImageVariantIdle(string storageId)
    {
        lock (_gate)
        {
            if (_clearing) return;
            TrimImageVariants(storageId);
        }

        OnImageIdle();
    }

    // Keep the most recently used variant and any leased variants. A resized card releases its old lease on swap.
    private void TrimImageVariants(string storageId)
    {
        var prefix = $"image:{storageId}:";
        var newest = _memory.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .MaxBy(pair => pair.Value.Touch);
        if (newest.Value is null) return;
        var obsolete = _memory.Where(pair => pair.Key != newest.Key &&
                                             pair.Key.StartsWith(prefix, StringComparison.Ordinal) &&
                                             pair.Value.CanEvict()).Select(pair => pair.Key).ToArray();
        foreach (var id in obsolete)
            Remove(id);
    }

    internal static bool CanKeepImage(Exception exception)
    {
        return exception switch
        {
            HttpRequestException http => http.StatusCode is null || (int)http.StatusCode >= 500,
            AppApiException app => app.StatusCode >= 500 || app.Code is AppApiError.Unreachable or AppApiError.Timeout,
            CacheBudgetException => true,
            _ => false
        };
    }

    internal async Task<IDisposable?> ReserveAnimationAsync(long bytes, CancellationToken token)
    {
        try
        {
            return await ReserveAsync(bytes, token).ConfigureAwait(false);
        }
        catch (CacheBudgetException)
        {
            return null;
        }
    }

    /// <summary>Tracks one decoded rendition and its current validation scope.</summary>
    private sealed class ImageEntry(ImagePreview image, string digest, string? entityTag, string accessScope)
    {
        public ImagePreview Image { get; } = image;
        public string Digest { get; } = digest;
        public string? EntityTag { get; set; } = entityTag;
        public string AccessScope { get; set; } = accessScope;
    }
}
