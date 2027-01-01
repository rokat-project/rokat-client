using Avalonia.Media.Imaging;
using Rokat.Client.Core.Transport;
using SkiaSharp;

namespace Rokat.Desktop.Services.Images;

/// <summary>Reads bounded server icon sources without replacing their original pixels or frames.</summary>
internal static class ServerBannerImageProcessor
{
    public static Task<ProfileAvatarContent> ReadAsync(Stream source, CancellationToken ct)
    {
        return Task.Run(async () =>
        {
            var content = await ImageContentReader.ReadAsync(source, ServerAppearanceLimits.BannerUploadBytes, ct)
                .ConfigureAwait(false);
            return Validate(content);
        }, ct);
    }

    public static Task<ProfileAvatarContent> FromBytesAsync(byte[] content, CancellationToken ct)
    {
        return Task.Run(() => Validate(content), ct);
    }

    /// <summary>Inspects a published icon once and keeps its compressed frames only when animated.</summary>
    internal static Task<(Bitmap? Still, ProfileAvatarContent? Animation)> DecodeStoredPreviewAsync(
        byte[] content, CancellationToken ct)
    {
        return Task.Run<(Bitmap?, ProfileAvatarContent?)>(() =>
        {
            if (content.Length is 0 or > ServerAppearanceLimits.BannerStoredBytes)
                throw new InvalidDataException("Invalid server image size.");
            using var data = SKData.CreateCopy(content);
            using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Invalid server image.");
            if (!CanDecodeStoredPreview(codec, content.Length)) throw new InvalidDataException();
            ct.ThrowIfCancellationRequested();
            if (codec.FrameCount > 1)
                return (null, new ProfileAvatarContent(ImageContentReader.ServerContentType(codec.EncodedFormat)!, content));
            using var stream = new MemoryStream(content, false);
            return (new Bitmap(stream), null);
        }, ct);
    }

    internal static bool CanDecodeStoredPreview(SKCodec codec, int bytes) =>
        bytes is > 0 and <= ServerAppearanceLimits.BannerStoredBytes &&
        codec.Info.Width is > 0 and <= 2048 && codec.Info.Height is > 0 and <= 2048 &&
        (codec.FrameCount <= 1 || codec.EncodedFormat is SKEncodedImageFormat.Gif or SKEncodedImageFormat.Webp);

    private static ProfileAvatarContent Validate(byte[] content)
    {
        if (content.Length is 0 or > ServerAppearanceLimits.BannerUploadBytes)
            throw new InvalidDataException("Invalid server image size.");
        using var data = SKData.CreateCopy(content);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Invalid server image.");
        if (codec.Info.Width <= 0 || codec.Info.Height <= 0 ||
            (long)codec.Info.Width * codec.Info.Height > 16_000_000)
            throw new InvalidDataException("Use an image up to 16 megapixels.");
        var type = ImageContentReader.ServerContentType(codec.EncodedFormat);
        if (type is null || codec.FrameCount > 1 &&
            codec.EncodedFormat is not (SKEncodedImageFormat.Gif or SKEncodedImageFormat.Webp))
            throw new InvalidDataException("Use PNG, JPEG, WebP or GIF.");
        return new ProfileAvatarContent(type, content);
    }
}
