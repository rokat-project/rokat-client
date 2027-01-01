using Avalonia;
using SkiaSharp;

namespace Rokat.Desktop.Services.Images;

/// <summary>Retains validated GIF or animated WebP bytes without expanding all animation frames into bitmaps.</summary>
public sealed class AnimatedImageSource
{
    private readonly byte[] _content;
    public int Width { get; }
    public int Height { get; }
    internal PixelSize DisplaySize { get; }
    private readonly int _frameCount;
    internal bool IsProfile { get; }
    internal ServerEmojiGifInspection? EmojiInspection { get; }
    internal bool IsServerEmoji => EmojiInspection.HasValue;
    internal int FrameCount => _frameCount;
    public long EncodedBytes => _content.LongLength;

    // Skia may retain dependent native frame data beyond our fixed compositing buffers.
    // For server emoji, charge a conservative additional allowance proportional to the
    // validated work estimate; ordinary profile and attachment reservations are unchanged.
    internal long PlaybackBytes =>
        checked((long)Width * Height * 4 * 2 + (long)DisplaySize.Width * DisplaySize.Height * 4 * 3 +
                EncodedBytes + (long)_frameCount * 128 + 65536 + (EmojiInspection?.WorkUnits ?? 0) * 3);

    private AnimatedImageSource(byte[] content, int width, int height, int frameCount, bool isProfile = false,
        PixelSize? displaySize = null, ServerEmojiGifInspection? emojiInspection = null)
    {
        _content = content;
        Width = width;
        Height = height;
        _frameCount = frameCount;
        IsProfile = isProfile;
        EmojiInspection = emojiInspection;
        DisplaySize = displaySize ?? new PixelSize(width, height);
    }

    internal Stream OpenStream()
    {
        return new MemoryStream(_content, false);
    }

    internal AnimatedImageSource WithDisplaySize(PixelSize size)
    {
        return size == DisplaySize
            ? this
            : new AnimatedImageSource(_content, Width, Height, _frameCount, IsProfile, size, EmojiInspection);
    }

    internal static AnimatedImageSource? FromProfile(byte[] content, SKCodec codec)
    {
        return codec is { EncodedFormat: SKEncodedImageFormat.Gif or SKEncodedImageFormat.Webp, FrameCount: > 1 }
            ? new AnimatedImageSource(content, codec.Info.Width, codec.Info.Height, codec.FrameCount, true)
            : null;
    }

    /// <summary>Retains a server emoji already admitted by the bounded emoji inspection.</summary>
    internal static AnimatedImageSource? FromServerEmoji(byte[] content, SKCodec codec, ServerEmojiGifInspection? gif)
    {
        return gif is { FrameCount: > 1 } scan
            ? new AnimatedImageSource(content, codec.Info.Width, codec.Info.Height, scan.FrameCount, true,
                emojiInspection: scan)
            : null;
    }

    internal static AnimatedImageSource? FromAttachment(byte[] content, SKCodec codec)
    {
        return codec is
        {
            EncodedFormat: SKEncodedImageFormat.Gif or SKEncodedImageFormat.Webp,
            FrameCount: > 1 and <= FilePreviewLimits.MaximumAnimationFrames
        }
            ? new AnimatedImageSource(content, codec.Info.Width, codec.Info.Height, codec.FrameCount)
            : null;
    }
}
