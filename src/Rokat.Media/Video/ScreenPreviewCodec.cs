using System.Buffers;
using Rokat.Contracts.Media;
using Rokat.Media.Frames;
using SkiaSharp;

namespace Rokat.Media.Video;

/// <summary>Encodes and validates bounded, metadata-free screen preview images.</summary>
internal static class ScreenPreviewCodec
{
    internal const int MaximumBytes = ScreenPreviewImage.MaximumBytes;
    private const int Width = VideoThumbnail.Width;
    private const int Height = VideoThumbnail.Height;
    private const int Stride = Width * 4;
    private const int PixelBytes = Stride * Height;

    /// <summary>Encodes a borrowed thumbnail without taking ownership of its pixels.</summary>
    internal static unsafe byte[]? Encode(VideoFrame thumbnail)
    {
        ArgumentNullException.ThrowIfNull(thumbnail);
        if (thumbnail.Width != Width || thumbnail.Height != Height || thumbnail.Stride < Stride ||
            (long)(Height - 1) * thumbnail.Stride + Stride > thumbnail.Pixels.Length ||
            thumbnail.Format is not (VideoPixelFormat.Bgra32 or VideoPixelFormat.Rgba32))
            return null;

        var color = thumbnail.Format == VideoPixelFormat.Bgra32 ? SKColorType.Bgra8888 : SKColorType.Rgba8888;
        fixed (byte* pixels = thumbnail.Pixels.Span)
        {
            // The pixmap borrows the pinned frame only for the duration of encoding.
            using var pixmap = new SKPixmap(new SKImageInfo(Width, Height, color, SKAlphaType.Opaque),
                (nint)pixels, thumbnail.Stride);
            foreach (var quality in new[] { 80, 65, 45, 30 })
            {
                using var data = pixmap.Encode(SKEncodedImageFormat.Jpeg, quality);
                if (data is null || data.Size > MaximumBytes) continue;
                var bytes = data.ToArray();
                if (ScreenPreviewImage.IsValid(bytes)) return bytes;
            }
        }

        return null;
    }

    /// <summary>Decodes a complete preview into an independently owned BGRA frame.</summary>
    internal static unsafe VideoFrame? Decode(byte[] jpeg)
    {
        ArgumentNullException.ThrowIfNull(jpeg);
        if (!ScreenPreviewImage.IsValid(jpeg)) return null;

        using var data = SKData.CreateCopy(jpeg);
        using var codec = SKCodec.Create(data);
        if (codec is null || codec.EncodedFormat != SKEncodedImageFormat.Jpeg ||
            codec.Info.Width != Width || codec.Info.Height != Height) return null;

        var info = new SKImageInfo(Width, Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var bitmap = new SKBitmap(info);
        var address = bitmap.GetPixels();
        if (address == 0 || bitmap.RowBytes != Stride ||
            codec.GetPixels(info, address, bitmap.RowBytes, new SKCodecOptions(0)) != SKCodecResult.Success)
            return null;

        var owner = MemoryPool<byte>.Shared.Rent(PixelBytes);
        try
        {
            new ReadOnlySpan<byte>((void*)address, PixelBytes).CopyTo(owner.Memory.Span);
            return new VideoFrame(owner, PixelBytes, Width, Height, Stride, VideoPixelFormat.Bgra32, TimeSpan.Zero);
        }
        catch
        {
            owner.Dispose();
            throw;
        }
    }
}
