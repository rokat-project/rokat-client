using Avalonia.Media.Imaging;
using SkiaSharp;

namespace Rokat.Desktop.Views.FileDialogs;

/// <summary>Shares bounded local image decodes between realized thumbnails and previews.</summary>
internal static class FileDialogImageCache
{
    private const int ThumbnailCapacity = 64;
    private const int PreviewCapacity = 8;
    private static readonly SemaphoreSlim Workers = new(3);
    private static readonly SemaphoreSlim NetworkReads = new(1);
    private static readonly object Gate = new();
    private static readonly Dictionary<(string Path, bool Preview, long Length, long Modified), Entry> Entries = new();
    private static long _clock;

    internal static bool IsSupported(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif";

    internal static async Task<Lease?> AcquireAsync(string path, bool preview, CancellationToken token)
    {
        try
        {
            // A stalled UNC share must not consume all local decode slots.
            var network = OperatingSystem.IsWindows() && path.StartsWith(@"\\", StringComparison.Ordinal);
            if (network) await NetworkReads.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await Workers.WaitAsync(token).ConfigureAwait(false);
                try { return await Task.Run(() => Acquire(path, preview, token), token).ConfigureAwait(false); }
                finally { Workers.Release(); }
            }
            finally { if (network) NetworkReads.Release(); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private static Lease? Acquire(string path, bool preview, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var key = (path, preview, stream.Length, File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks);
        lock (Gate)
        {
            if (Entries.TryGetValue(key, out var cached)) return Take(cached);
        }

        Bitmap? bitmap = null;
        try
        {
            bitmap = Decode(stream, preview, token);
            token.ThrowIfCancellationRequested();
            lock (Gate)
            {
                if (Entries.TryGetValue(key, out var existing)) return Take(existing);

                var capacity = preview ? PreviewCapacity : ThumbnailCapacity;
                if (Entries.Count(pair => pair.Key.Preview == preview) >= capacity)
                {
                    var victim = Entries.Where(pair => pair.Key.Preview == preview && pair.Value.References == 0)
                        .OrderBy(pair => pair.Value.LastUse).FirstOrDefault();
                    if (victim.Value is not null)
                    {
                        Entries.Remove(victim.Key);
                        victim.Value.Bitmap.Dispose();
                    }
                }

                var entry = new Entry(bitmap);
                bitmap = null;
                if (Entries.Count(pair => pair.Key.Preview == preview) < capacity)
                {
                    Entries.Add(key, entry);
                    entry.Cached = true;
                }

                return Take(entry);
            }
        }
        finally { bitmap?.Dispose(); }
    }

    private static Bitmap Decode(Stream stream, bool preview, CancellationToken token)
    {
        int length;
        bool portrait;
        // The codec may dispose its input. Keep the same open file for the subsequent decode.
        using (var input = new NonClosingStream(stream))
        using (var codec = SKCodec.Create(input) ?? throw new InvalidDataException("Unsupported image."))
        {
            var size = codec.Info;
            if (size.Width <= 0 || size.Height <= 0 || size.Width > 32768 || size.Height > 32768 ||
                (long)size.Width * size.Height > 40_000_000)
                throw new InvalidDataException("Image dimensions exceed preview limits.");

            portrait = size.Height > size.Width;
            length = Math.Min(preview ? 1024 : 160, Math.Max(size.Width, size.Height));
        }

        token.ThrowIfCancellationRequested();
        stream.Position = 0;
        return portrait ? Bitmap.DecodeToHeight(stream, length) : Bitmap.DecodeToWidth(stream, length);
    }

    private static Lease Take(Entry entry)
    {
        entry.References++;
        entry.LastUse = ++_clock;
        return new Lease(entry);
    }

    internal sealed class Entry(Bitmap bitmap)
    {
        internal Bitmap Bitmap { get; } = bitmap;
        internal int References;
        internal long LastUse;
        internal bool Cached;
    }

    internal sealed class Lease : IDisposable
    {
        private Entry? _entry;
        internal Lease(Entry entry) => _entry = entry;
        internal Bitmap Bitmap => _entry!.Bitmap;

        public void Dispose()
        {
            lock (Gate)
            {
                if (_entry is not { } entry) return;
                _entry = null;
                if (--entry.References == 0 && !entry.Cached) entry.Bitmap.Dispose();
            }
        }
    }

    private sealed class NonClosingStream(Stream stream) : Stream
    {
        public override bool CanRead => stream.CanRead;
        public override bool CanSeek => stream.CanSeek;
        public override bool CanWrite => false;
        public override long Length => stream.Length;
        public override long Position { get => stream.Position; set => stream.Position = value; }
        public override int Read(byte[] buffer, int offset, int count) => stream.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => stream.Read(buffer);
        public override long Seek(long offset, SeekOrigin origin) => stream.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
