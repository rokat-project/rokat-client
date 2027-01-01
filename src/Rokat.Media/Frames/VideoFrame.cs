using System.Buffers;

namespace Rokat.Media.Frames;

public enum VideoPixelFormat
{
    Bgra32,
    Rgba32
}

/// <summary>Retains immutable packed BGRA/RGBA channels. Each retained frame owns an independent reference; SDK pointers never leave their adapter.</summary>
public sealed class VideoFrame : IDisposable
{
    private readonly SharedPixels _owner;
    private int _disposed;

    public VideoFrame(IMemoryOwner<byte> pixels, int byteCount, int width, int height,
        int stride, VideoPixelFormat format, TimeSpan timestamp, int? captureCadenceFps = null)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        var storage = pixels.Memory;
        Pixels = storage[..byteCount];
        var padding = Math.Min(storage.Length - byteCount, VideoFrameMemoryPool.PlanePaddingBytes);
        PixelsWithPadding = storage[..(byteCount + padding)];
        _owner = new SharedPixels(pixels);
        Width = width;
        Height = height;
        Stride = stride;
        Format = format;
        Timestamp = timestamp;
        CaptureCadenceFps = captureCadenceFps;
    }

    private VideoFrame(VideoFrame source, TimeSpan timestamp, int? captureCadenceFps)
    {
        _owner = source._owner;
        Pixels = source.Pixels;
        PixelsWithPadding = source.PixelsWithPadding;
        Width = source.Width;
        Height = source.Height;
        Stride = source.Stride;
        Format = source.Format;
        Timestamp = timestamp;
        CaptureCadenceFps = captureCadenceFps ?? source.CaptureCadenceFps;
    }

    public ReadOnlyMemory<byte> Pixels { get; }
    internal ReadOnlyMemory<byte> PixelsWithPadding { get; }
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public VideoPixelFormat Format { get; }
    public TimeSpan Timestamp { get; }

    /// <summary>Reports a capture adapter's applied cadence when it paced frames before pixel preparation.</summary>
    public int? CaptureCadenceFps { get; }

    /// <summary>Identifies retained leases of the same immutable pixels without comparing or hashing a full frame.</summary>
    public bool SharesPixelsWith(VideoFrame other)
    {
        return ReferenceEquals(_owner, other._owner);
    }

    /// <summary>Creates an independent frame lease without copying pixels; the producer must stop writing before transferring the first frame.</summary>
    public VideoFrame Retain(TimeSpan? timestamp = null, int? captureCadenceFps = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0 || !_owner.TryRetain(), this);
        try
        {
            return new VideoFrame(this, timestamp ?? Timestamp, captureCadenceFps);
        }
        catch
        {
            _owner.Release();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _owner.Release();
    }

    /// <summary>Keeps one pixel owner alive until every frame lease has been released, without resurrecting a returned pooled buffer.</summary>
    private sealed class SharedPixels(IMemoryOwner<byte> owner)
    {
        private int _references = 1;

        public bool TryRetain()
        {
            var observed = Volatile.Read(ref _references);
            while (observed > 0)
            {
                var current = Interlocked.CompareExchange(ref _references, checked(observed + 1), observed);
                if (current == observed) return true;
                observed = current;
            }

            return false;
        }

        public void Release()
        {
            if (Interlocked.Decrement(ref _references) == 0) owner.Dispose();
        }
    }
}
