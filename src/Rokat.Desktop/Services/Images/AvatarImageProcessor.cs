using Avalonia;
using Avalonia.Media.Imaging;
using Rokat.Client.Core.Transport;
using SkiaSharp;

namespace Rokat.Desktop.Services.Images;

/// <summary>Decodes desktop images away from the UI thread and normalizes uploads within the avatar dimensions.</summary>
public static class AvatarImageProcessor
{
    public static Task<ProfileAvatarContent> CreateUploadAsync(Stream source,
        CancellationToken cancellationToken = default)
    {
        return CreateUploadAsync(source, false, cancellationToken);
    }

    public static Task<ProfileAvatarContent> CreateUploadAsync(Stream source, bool banner,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(async () =>
        {
            var limit = banner ? ProfileConstants.MaximumBannerUploadBytes : AvatarConstants.MaximumUploadBytes;
            var bytes = await ImageContentReader.ReadAsync(source, limit, cancellationToken).ConfigureAwait(false);
            using var data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Invalid profile image.");
            Validate(codec);
            var width = banner ? ProfileConstants.MaximumBannerWidth : AvatarConstants.MaximumDimension;
            var height = banner ? ProfileConstants.MaximumBannerHeight : AvatarConstants.MaximumDimension;
            var fits = codec.Info.Width <= width && codec.Info.Height <= height;
            if (codec.EncodedFormat == SKEncodedImageFormat.Gif)
            {
                if (!fits)
                    throw new InvalidDataException("Animated profile dimensions exceed the limit.");
                return new ProfileAvatarContent("image/gif", bytes);
            }

            // The server stores animations at their original size. Keep resizing oversized WebP as a still.
            if (fits && codec is { EncodedFormat: SKEncodedImageFormat.Webp, FrameCount: > 1 })
                return new ProfileAvatarContent("image/webp", bytes);

            if (codec.EncodedFormat is not (SKEncodedImageFormat.Png or SKEncodedImageFormat.Jpeg
                or SKEncodedImageFormat.Webp))
                throw new InvalidDataException("Unsupported profile image.");
            using var imageStream = new MemoryStream(bytes, false);
            using var original = new Bitmap(imageStream);
            var scale = Math.Min(1d,
                Math.Min(width / (double)original.PixelSize.Width, height / (double)original.PixelSize.Height));
            using var resized = original.CreateScaledBitmap(new PixelSize(
                Math.Max(1, (int)(original.PixelSize.Width * scale)),
                Math.Max(1, (int)(original.PixelSize.Height * scale))));
            using var output = new MemoryStream();
            resized.Save(output, PngBitmapEncoderOptions.Default);
            cancellationToken.ThrowIfCancellationRequested();
            if (output.Length == 0 || output.Length > limit)
                throw new InvalidDataException("Profile image exceeds the upload limit.");
            return new ProfileAvatarContent("image/png", output.ToArray());
        }, cancellationToken);
    }

    internal static void Validate(SKCodec codec)
    {
        _ = GetDecodedByteCount(codec.Info, maximumDimension: 8192);
    }

    private static long DecodedBytes(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Invalid profile image.");
        return GetDecodedByteCount(codec.Info);
    }

    private static long GetDecodedByteCount(SKImageInfo info, int? maximumDimension = null)
    {
        var pixels = (long)info.Width * info.Height;
        if (info.Width <= 0 || info.Height <= 0 ||
            pixels > ProfileConstants.MaximumDecodedFrameBytes / 4 ||
            (maximumDimension is { } dimension && (info.Width > dimension || info.Height > dimension)))
            throw new InvalidDataException("Profile image decoding budget exceeded.");

        return pixels * 4;
    }

    internal static Task<Bitmap> DecodeAsync(byte[] bytes, CancellationToken cancellationToken, bool banner = false)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new PreparedImage(bytes).Decode(cancellationToken, banner);
        }, cancellationToken);
    }

    internal static Task<Bitmap> DecodeAsync(PreparedImage source, CancellationToken cancellationToken)
    {
        return Task.Run(() => source.Decode(cancellationToken), cancellationToken);
    }

    /// <summary>Retains a validated image source so callers can reserve its canvas budget before decoding once.</summary>
    internal sealed class PreparedImage(byte[] bytes)
    {
        public long SourceBytes { get; } = DecodedBytes(bytes);

        internal Bitmap Decode(CancellationToken cancellationToken, bool banner = false)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = new MemoryStream(bytes, false);
            using var original = new Bitmap(stream);
            var result = Resize(original,
                banner ? ProfileConstants.MaximumBannerWidth : AvatarConstants.MaximumDimension);
            if (!cancellationToken.IsCancellationRequested) return result;

            result.Dispose();
            cancellationToken.ThrowIfCancellationRequested();

            return result;
        }
    }

    private static Bitmap Resize(Bitmap source, int maximumDimension)
    {
        var size = source.PixelSize;
        var scale = Math.Min(1d, maximumDimension / (double)Math.Max(size.Width, size.Height));
        return source.CreateScaledBitmap(
            new PixelSize(Math.Max(1, (int)Math.Round(size.Width * scale)),
                Math.Max(1, (int)Math.Round(size.Height * scale))));
    }
}
