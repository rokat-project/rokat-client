using System.Buffers;
using Rokat.Media.Frames;

namespace Rokat.Media.Video;

/// <summary>Copies a borrowed frame into a fixed small image so static previews never retain full decoded buffers.</summary>
public static class VideoThumbnail
{
    public const int Width = 320;
    public const int Height = 180;

    public static VideoFrame Copy(VideoFrame frame)
    {
        if (frame.Width is < 1 or > 7680 || frame.Height is < 1 or > 4320 || frame.Stride < checked(frame.Width * 4)
            || frame.Pixels.Length < checked(frame.Stride * frame.Height))
            throw new InvalidDataException("Thumbnail pixels do not match the video dimensions.");
        var owner = MemoryPool<byte>.Shared.Rent(Width * Height * 4);
        try
        {
            var source = frame.Pixels.Span;
            var pixels = owner.Memory.Span[..(Width * Height * 4)];
            pixels.Clear();
            var scale = Math.Min((double)Width / frame.Width, (double)Height / frame.Height);
            var width = Math.Max(1, (int)(frame.Width * scale));
            var height = Math.Max(1, (int)(frame.Height * scale));
            var offsetX = (Width - width) / 2;
            var offsetY = (Height - height) / 2;
            for (var y = 0; y < Height; y++)
                for (var x = 0; x < Width; x++)
                    pixels[(y * Width + x) * 4 + 3] = 255;
            for (var y = 0; y < height; y++)
                for (var x = 0; x < width; x++)
                {
                    var sourceOffset = (int)((long)y * frame.Height / height) * frame.Stride +
                                       (int)((long)x * frame.Width / width) * 4;
                    source.Slice(sourceOffset, 4).CopyTo(pixels.Slice(((y + offsetY) * Width + x + offsetX) * 4, 4));
                }

            return new VideoFrame(owner, Width * Height * 4, Width, Height, Width * 4, frame.Format, frame.Timestamp);
        }
        catch
        {
            owner.Dispose();
            throw;
        }
    }
}
