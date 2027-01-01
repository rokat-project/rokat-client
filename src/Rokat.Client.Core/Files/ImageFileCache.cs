using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rokat.Client.Core.Transport;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Core.Files;

/// <summary>Stores image bytes atomically and evicts the least recently used files to enforce the disk budget.</summary>
public sealed class ImageFileCache
{
    private const int MaximumHeaderBytes = 4096;
    private readonly SemaphoreSlim _diskGate = new(1, 1);
    private readonly string _directory;
    private readonly long _maximumBytes;
    private readonly Task _initialization;
    private long? _diskBytes;
    private long _nextReadLogAt, _readFailures;
    private long _nextWriteLogAt, _writeFailures;

    public ImageFileCache(string directory, long maximumBytes = 512L * 1024 * 1024)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        _directory = Path.GetFullPath(directory);
        _maximumBytes = maximumBytes;
        _initialization = Task.Run(Initialize);
    }

    /// <summary>Waits for the one startup pass without allowing a single caller to cancel shared initialization.</summary>
    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        return _initialization.WaitAsync(cancellationToken);
    }

    public static string Hash(string value)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    public async Task ClearAsync()
    {
        await _initialization.ConfigureAwait(false);
        await _diskGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _diskBytes = null;
            if (Directory.Exists(_directory))
            {
                if ((File.GetAttributes(_directory) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("The image cache directory must not be a symbolic link.");
                foreach (var path in Directory.EnumerateFiles(_directory)) File.Delete(path);
            }

            _diskBytes = 0;
        }
        finally
        {
            _diskGate.Release();
        }
    }

    public async Task<CachedImageFile> ReadAsync(ImageFileKey key, long maximumImageBytes,
        Func<string?, CancellationToken, Task<ImageFileResponse>> fetch, CancellationToken cancellationToken,
        ImageMemoryValidator? memory = null)
    {
        var id = key.StorageId;
        {
            // A pinned decoded image already owns the bytes represented by its validator: do not touch the disk.
            var saved = memory is null
                ? await TryReadAsync(id, maximumImageBytes, cancellationToken).ConfigureAwait(false)
                : null;
            var entityTag = memory?.EntityTag ?? saved?.Header.EntityTag;
            ImageFileResponse response;
            try
            {
                response = await fetch(entityTag, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (!IsTransientFailure(exception))
            {
                // Never serve stale bytes after a denied, missing or failed validation.
                await RemoveAsync(id).ConfigureAwait(false);
                throw;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (response.Content is null)
            {
                if (entityTag is null || response.EntityTag != entityTag)
                    throw new InvalidDataException("An image validation response has no matching cached content.");
                return new CachedImageFile(saved?.Content, memory?.Digest ?? saved!.Header.Digest, true, entityTag);
            }

            var bytes = response.Content;
            if (bytes.LongLength <= 0 || bytes.LongLength > maximumImageBytes)
                throw new InvalidDataException("The image exceeds the encoded size limit.");
            var digest = Convert.ToHexString(SHA256.HashData(bytes));
            if (!string.IsNullOrWhiteSpace(response.EntityTag))
                await TryWriteAsync(id, new ImageHeader(response.EntityTag, digest, bytes.Length), bytes,
                        cancellationToken)
                    .ConfigureAwait(false);
            else await RemoveAsync(id).ConfigureAwait(false);
            return new CachedImageFile(bytes, digest, !string.IsNullOrWhiteSpace(response.EntityTag),
                response.EntityTag);
        }
    }

    private async Task<SavedImage?> TryReadAsync(string id, long maximumImageBytes, CancellationToken token)
    {
        await _initialization.WaitAsync(token).ConfigureAwait(false);
        await _diskGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            EnsureDirectory();
            var path = Path.Combine(_directory, id + ".image");
            if (!File.Exists(path)) return null;
            SavedImage saved;
            await using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
            {
                if (input.Length > maximumImageBytes + MaximumHeaderBytes + sizeof(int)) return null;
                var lengthBytes = new byte[sizeof(int)];
                await input.ReadExactlyAsync(lengthBytes, token).ConfigureAwait(false);
                var length = BitConverter.ToInt32(lengthBytes);
                if (length is <= 0 or > MaximumHeaderBytes) return null;
                var json = new byte[length];
                await input.ReadExactlyAsync(json, token).ConfigureAwait(false);
                var header = JsonSerializer.Deserialize(json, ImageFileJsonContext.Default.ImageHeader);
                if (header is null || !EntityTagHeaderValue.TryParse(header.EntityTag, out _) ||
                    header.Size <= 0 || header.Size > maximumImageBytes || input.Length - input.Position != header.Size)
                    return null;
                var content = new byte[header.Size];
                await input.ReadExactlyAsync(content, token).ConfigureAwait(false);
                if (Convert.ToHexString(SHA256.HashData(content)) != header.Digest) return null;
                saved = new SavedImage(header, content);
            }
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            return saved;
        }
        catch (Exception exception) when (IsStorageFailure(exception) || exception is JsonException)
        {
            if (exception is not FileNotFoundException)
                ReportStorageFailure(exception, "ReadCache", ref _nextReadLogAt, ref _readFailures);
            return null;
        }
        finally
        {
            _diskGate.Release();
        }
    }

    private async Task TryWriteAsync(string id, ImageHeader header, byte[] content, CancellationToken token)
    {
        await _initialization.WaitAsync(token).ConfigureAwait(false);
        await _diskGate.WaitAsync(token).ConfigureAwait(false);
        string? temporary = null;
        try
        {
            EnsureDirectory();
            var json = JsonSerializer.SerializeToUtf8Bytes(header, ImageFileJsonContext.Default.ImageHeader);
            var size = sizeof(int) + json.Length + content.LongLength;
            if (size > _maximumBytes || json.Length > MaximumHeaderBytes) return;
            var path = Path.Combine(_directory, id + ".image");
            temporary = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".tmp");
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             81920, true))
            {
                await output.WriteAsync(BitConverter.GetBytes(json.Length), token).ConfigureAwait(false);
                await output.WriteAsync(json, token).ConfigureAwait(false);
                await output.WriteAsync(content, token).ConfigureAwait(false);
                await output.FlushAsync(token).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            var replacedBytes = GetFileLength(path);
            if (_diskBytes is not { } total || total - replacedBytes > _maximumBytes - size)
                TrimToBudget(size, path, replacedBytes, token);
            else
                token.ThrowIfCancellationRequested();
            File.Move(temporary, path, true);
            _diskBytes += size - replacedBytes;
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            _diskBytes = null;
            ReportStorageFailure(exception, "WriteCache", ref _nextWriteLogAt, ref _writeFailures);
            /* A disposable cache must not prevent online image reads. */
        }
        finally
        {
            if (temporary is not null) TryDelete(temporary);
            _diskGate.Release();
        }
    }

    public async Task RemoveAsync(string id)
    {
        await _initialization.ConfigureAwait(false);
        await _diskGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var path = Path.Combine(_directory, id + ".image");
            var size = GetFileLength(path);
            File.Delete(path);
            _diskBytes -= size;
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            _diskBytes = null;
        }
        finally
        {
            _diskGate.Release();
        }
    }

    private void Initialize()
    {
        try
        {
            EnsureDirectory();
            foreach (var path in Directory.EnumerateFiles(_directory, "*.tmp")) TryDelete(path);
            TrimToBudget();
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
            ClientFailureDiagnostics.Record(exception, "ImageDiskCache", stage: "InitializeCache");
            // Startup failure cannot make an optional cache a prerequisite for online images.
            // A later write can recreate storage and reestablish the on-disk size.
        }
    }

    private static void ReportStorageFailure(Exception error, string stage, ref long nextLogAt, ref long count)
    {
        // Cache reads and writes are already serialized with the disk gate.
        count++;
        var now = Environment.TickCount64;
        if (now < nextLogAt) return;
        ClientFailureDiagnostics.Record(error, "ImageDiskCache", stage: stage, count: count);
        nextLogAt = now + 60_000;
        count = 0;
    }

    private void EnsureDirectory()
    {
        Directory.CreateDirectory(_directory);
        if ((File.GetAttributes(_directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The image cache directory must not be a symbolic link.");
    }

    private static long GetFileLength(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? file.Length : 0;
    }

    private void TrimToBudget(long incomingBytes = 0, string? replacementPath = null, long replacedBytes = 0,
        CancellationToken token = default)
    {
        var files = new DirectoryInfo(_directory).GetFiles("*.image");
        var total = files.Sum(file => file.Length);
        var mustEvict = total - replacedBytes > _maximumBytes - incomingBytes;
        if (mustEvict)
            Array.Sort(files, (left, right) => left.LastWriteTimeUtc.CompareTo(right.LastWriteTimeUtc));

        // Once eviction begins, finish the write so cancellation cannot discard its replacement.
        token.ThrowIfCancellationRequested();
        _diskBytes = null;
        if (mustEvict)
        {
            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            foreach (var file in files)
            {
                if (total - replacedBytes <= _maximumBytes - incomingBytes) break;
                if (string.Equals(file.FullName, replacementPath, pathComparison)) continue;
                var size = file.Length;
                file.Delete();
                total -= size;
            }
        }

        _diskBytes = total;
    }

    private static bool IsStorageFailure(Exception exception)
    {
        return exception is IOException or UnauthorizedAccessException;
    }

    private static bool IsTransientFailure(Exception exception)
    {
        return exception switch
        {
            OperationCanceledException => true,
            HttpRequestException http => http.StatusCode is null || (int)http.StatusCode >= 500,
            AppApiException api => api.StatusCode >= 500 || api.Code is AppApiError.Unreachable or AppApiError.Timeout,
            _ => false
        };
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (IsStorageFailure(exception))
        {
        }
    }

    internal sealed record ImageHeader(string EntityTag, string Digest, int Size);

    private sealed record SavedImage(ImageHeader Header, byte[] Content);
}

/// <summary>Provides reflection-free metadata for cached image headers.</summary>
[JsonSerializable(typeof(ImageFileCache.ImageHeader))]
internal sealed partial class ImageFileJsonContext : JsonSerializerContext;
