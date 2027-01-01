using Avalonia;
using Rokat.Desktop.Services.Images;
using SkiaSharp;

namespace Rokat.Desktop.Models.Files;

/// <summary>Identifies raster attachments and checks decoded image dimensions before allocating a bitmap.</summary>
public static class AttachmentImageInfo
{
    private const long MaximumImagePixels = 64_000_000;
    public const int MaximumOriginalBytes = 64 * 1024 * 1024;

    public static bool IsImage(FileAttachmentDto attachment)
    {
        return IsImage(attachment.FileName, attachment.ContentType);
    }

    public static bool IsImage(string fileName, string? contentType) =>
        FileContentKinds.IsImage(fileName, contentType);

    public static bool IsGif(FileAttachmentDto attachment)
    {
        return string.Equals(attachment.ContentType, "image/gif", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(Path.GetExtension(attachment.FileName), ".gif", StringComparison.OrdinalIgnoreCase);
    }

    public static bool MayAnimate(FileAttachmentDto attachment)
    {
        return attachment.IsAnimated || IsGif(attachment) ||
               string.Equals(attachment.ContentType, "image/webp",
                   StringComparison.OrdinalIgnoreCase) ||
               string.Equals(Path.GetExtension(attachment.FileName),
                   ".webp", StringComparison.OrdinalIgnoreCase);
    }

    public static string FormatSize(long size)
    {
        return size switch
        {
            >= 1_073_741_824 => $"{size / 1_073_741_824d:0.#} GB",
            >= 1_048_576 => $"{size / 1_048_576d:0.#} MB",
            >= 1024 => $"{size / 1024d:0.#} KB",
            _ => $"{Math.Max(0, size)} B"
        };
    }

    internal static (PixelSize Size, AnimatedImageSource? Animation) Inspect(byte[] bytes, bool thumbnail)
    {
        if (bytes.Length is 0 or > MaximumOriginalBytes)
            throw new InvalidDataException("The encoded image exceeds the viewer limit.");
        // The wrapper owns the managed stream; the codec owns its SKManagedStream
        // bridge (SKCodec.Create(Stream)). No full decoded pixel buffer is allocated.
        using var stream = new MemoryStream(bytes, false);
        using var codec = SKCodec.Create(stream);
        if (codec is not
            {
                EncodedFormat: SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Webp
                    or SKEncodedImageFormat.Gif or SKEncodedImageFormat.Bmp
            })
            throw new InvalidDataException("The raster image format is unavailable.");
        var info = codec.Info;
        var animated = codec.EncodedFormat == SKEncodedImageFormat.Gif ||
                       codec is { EncodedFormat: SKEncodedImageFormat.Webp, FrameCount: > 1 };
        var displayAnimation = thumbnail && animated;
        var byteLimit = thumbnail
            ? displayAnimation ? FilePreviewLimits.MaximumAnimationBytes : FilePreviewLimits.MaximumBytes
            : MaximumOriginalBytes;
        if (bytes.Length > byteLimit || (animated && codec.FrameCount > FilePreviewLimits.MaximumAnimationFrames))
            throw new InvalidDataException("The image exceeds its encoded size or animation frame limit.");
        var maximumPixels = thumbnail
            ? displayAnimation
                ? (long)FilePreviewLimits.DirectAnimationWidth * FilePreviewLimits.DirectAnimationHeight
                : (long)FilePreviewLimits.MaximumDimension * FilePreviewLimits.MaximumDimension
            : MaximumImagePixels;
        if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > maximumPixels)
            throw new InvalidDataException("The decoded image exceeds the viewer limit.");
        if (thumbnail && (info.Width >
                          (displayAnimation
                              ? FilePreviewLimits.DirectAnimationWidth
                              : FilePreviewLimits.MaximumDimension) ||
                          info.Height > (displayAnimation
                              ? FilePreviewLimits.DirectAnimationHeight
                              : FilePreviewLimits.MaximumDimension)))
            throw new InvalidDataException("The preview dimensions exceed the viewer limit.");
        // Metadata does not prove that all pixels decode; the existing viewer
        // handles a later Bitmap failure and keeps the original download action.
        return (new PixelSize(info.Width, info.Height), AnimatedImageSource.FromAttachment(bytes, codec));
    }
}

public sealed class AttachmentActionEventArgs(FileAttachmentDto attachment) : EventArgs
{
    public FileAttachmentDto Attachment { get; } = attachment;
}
