using System.Text.Json;
using System.Text.Json.Serialization;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Services.Files;
using SkiaSharp;

namespace Rokat.Desktop.Services.Cache;

/// <summary>Shares authorized audio tags and small static thumbnails with the existing image budgets and reset.</summary>
public sealed partial class ClientCache
{
    private const int AudioThumbnailSize = 168;
    private const int MaximumAudioPreviewBytes = 192 * 1024;

    internal async Task<AudioPreview> ReadAudioAsync(FileContentCacheKey key, long length, IFilePlaybackApi api,
        string accessToken, CancellationToken token, Func<CancellationToken, Task> validate)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, LifetimeToken());
        token = lifetime.Token;
        token.ThrowIfCancellationRequested();
        if (length <= 12) return new AudioPreview(null, null, null);

        var imageKey = new ImageFileKey(key.ServerAddress, key.InstanceId, key.UserId, key.FileId, true)
        { AudioPreview = true };
        var conditional = api as IConditionalFilePlaybackApi;
        var storageId = conditional is null ? ImageFileCache.Hash($"transient|{imageKey.StorageId}") : imageKey.StorageId;
        var scope = ImageFileCache.Hash($"{key.Attachment}|{key.ReferenceId:D}|{key.Version}|{length}|{accessToken}");
        var id = $"audio:{storageId}:{scope}";
        // Recheck even resident thumbnails. A file can be removed remotely while this catalog is open.
        var entry = await LoadSharedAsync(id, LoadAsync, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var lease = entry.Cover is null ? null :
            await DecodeImageAsync(true, storageId, entry.Cover, ImageVariantId(storageId, null), scope, null, token)
                .ConfigureAwait(false);
        return AudioPreview.FromLease(entry.Title, entry.Artist, lease);

        async Task<AudioEntry> LoadAsync(CancellationToken readToken)
        {
            try
            {
                // Private bot results can refer to the same FileId as ordinary messages. A transient
                // read must neither consult nor evict the persistent copy of that message.
                var file = conditional is null
                    ? new CachedImageFile((await FetchAsync(null, readToken).ConfigureAwait(false)).Content,
                        string.Empty, false, null)
                    : await _files.ReadAsync(imageKey, MaximumAudioPreviewBytes, FetchAsync, readToken)
                        .ConfigureAwait(false);
                var tags = JsonSerializer.Deserialize(file.Content!, AudioPreviewJsonContext.Default.AudioMetadata)
                           ?? throw new JsonException();
                return new AudioEntry(tags.Title, tags.Artist,
                    tags.Artwork is null ? null : file with { Content = tags.Artwork });
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException &&
                                              !CanKeepImage(exception))
            {
                RemoveImageVariants(storageId);
                if (exception is JsonException) await _files.RemoveAsync(storageId).ConfigureAwait(false);
                throw;
            }
        }

        async Task<ImageFileResponse> FetchAsync(string? tag, CancellationToken readToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(readToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            // One small conditional read also supplies the parser with the most frequently accessed bytes.
            var prefix = new byte[Math.Clamp(length / 32, 12, 4096)];
            await validate(timeout.Token).ConfigureAwait(false);
            var response = conditional is null
                ? new FilePrefixResponse(await api.ReadFileRangeAsync(key.ServerAddress, accessToken, key.ReferenceId,
                    key.Attachment, length, 0, prefix, timeout.Token).ConfigureAwait(false), null)
                : await conditional.ReadFilePrefixAsync(key.ServerAddress, accessToken, key.ReferenceId,
                    key.Attachment, length, prefix, tag, timeout.Token).ConfigureAwait(false);
            if (response.Count == 0) return new ImageFileResponse(response.EntityTag, null);
            if (response.Count != prefix.Length) throw new EndOfStreamException();
            var remaining = Math.Min(length - 1, 4L * 1024 * 1024) - prefix.Length;
            var requests = 1;
            long start = 0;
            var window = prefix;
            // Ogg comments span many small pages. Group their headers and bodies into larger ranges.
            var ahead = prefix.AsSpan().StartsWith("OggS"u8) ? Math.Min(length / 8, 128 * 1024) : prefix.Length;
            var tags = await AudioMetadataReader.ReadAsync(length, ReadAsync, timeout.Token).ConfigureAwait(false);
            if (tags.Artwork is { } artwork)
            {
                await _decodeGate.WaitAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    tags = tags with { Artwork = MakeAudioThumbnail(artwork) };
                }
                finally
                {
                    _decodeGate.Release();
                }
            }

            return new ImageFileResponse(response.EntityTag,
                JsonSerializer.SerializeToUtf8Bytes(tags, AudioPreviewJsonContext.Default.AudioMetadata));

            async Task<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct)
            {
                // Nearby atom and chunk headers share one window, including a moov box at the end of an M4A.
                var copied = offset >= start && offset - start < window.Length
                    ? Math.Min(buffer.Length, window.Length - (int)(offset - start)) : 0;
                if (copied > 0) window.AsMemory((int)(offset - start), copied).CopyTo(buffer);
                if (copied == buffer.Length) return copied;
                offset += copied;
                buffer = buffer[copied..];
                if (++requests > 32 || buffer.Length > remaining)
                    throw new InvalidDataException("Audio metadata exceeds the range budget.");
                var count = (int)Math.Min(Math.Min(remaining, length - offset), Math.Max(buffer.Length, ahead));
                await validate(ct).ConfigureAwait(false);
                remaining -= count;
                if (count == buffer.Length)
                    return copied + await api.ReadFileRangeAsync(key.ServerAddress, accessToken, key.ReferenceId,
                        key.Attachment, length, offset, buffer, ct).ConfigureAwait(false);
                start = offset;
                window = new byte[count];
                var received = await api.ReadFileRangeAsync(key.ServerAddress, accessToken, key.ReferenceId,
                    key.Attachment, length, offset, window, ct).ConfigureAwait(false);
                if (received != count) throw new EndOfStreamException();
                window.AsMemory(0, buffer.Length).CopyTo(buffer);
                return copied + buffer.Length;
            }
        }
    }

    private static byte[]? MakeAudioThumbnail(byte[] source)
    {
        try
        {
            using var data = SKData.CreateCopy(source);
            using var codec = SKCodec.Create(data);
            if (codec is not { EncodedFormat: SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png }) return null;
            var info = codec.Info;
            if (info.Width is <= 0 or > 8192 || info.Height is <= 0 or > 8192 ||
                (long)info.Width * info.Height > 16_777_216) return null;
            var scale = Math.Min(1f, (float)AudioThumbnailSize / Math.Max(info.Width, info.Height));
            var size = codec.GetScaledDimensions(scale);
            using var decoded = SKBitmap.Decode(codec,
                new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
            if (decoded is null) return null;
            var width = Math.Max(1, (int)Math.Round(info.Width * scale));
            var height = Math.Max(1, (int)Math.Round(info.Height * scale));
            using var thumbnail = decoded.Resize(new SKImageInfo(width, height),
                new SKSamplingOptions(SKFilterMode.Linear));
            using var png = thumbnail?.Encode(SKEncodedImageFormat.Png, 100);
            return png?.ToArray();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Corrupt artwork does not invalidate the artist and track name.
            return null;
        }
    }

    private sealed record AudioEntry(string? Title, string? Artist, CachedImageFile? Cover);
}

/// <summary>Serializes the local thumbnail and text without reflection in Native AOT builds.</summary>
[JsonSerializable(typeof(AudioMetadata))]
internal sealed partial class AudioPreviewJsonContext : JsonSerializerContext;
