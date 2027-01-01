using Rokat.Client.Core.Transport;
using SkiaSharp;

namespace Rokat.Desktop.Services.Images;

/// <summary>Reads bounded server covers while retaining original image pixels and animation frames for framing.</summary>
internal static class ServerCoverImageProcessor
{
    public static Task<ProfileAvatarContent> ReadAsync(Stream source, CancellationToken ct)
    {
        return Task.Run(async () =>
        {
            var content = await ImageContentReader.ReadAsync(source, ServerAppearanceLimits.CoverUploadBytes, ct)
                .ConfigureAwait(false);
            return Validate(content);
        }, ct);
    }

    public static Task<ProfileAvatarContent> FromBytesAsync(byte[] content, CancellationToken ct)
    {
        return Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            return Validate(content);
        }, ct);
    }

    private static ProfileAvatarContent Validate(byte[] content)
    {
        if (content.Length is 0 or > ServerAppearanceLimits.CoverUploadBytes)
            throw new InvalidDataException("Invalid server cover size.");
        using var data = SKData.CreateCopy(content);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Invalid server cover.");
        AvatarImageProcessor.Validate(codec);
        var type = ImageContentReader.ServerContentType(codec.EncodedFormat)
            ?? throw new InvalidDataException("Use PNG, JPEG, WebP or GIF.");
        if (type == "image/gif" || codec is { EncodedFormat: SKEncodedImageFormat.Webp, FrameCount: > 1 })
        {
            if (codec.Info.Width > ServerAppearanceLimits.CoverWidth ||
                codec.Info.Height > ServerAppearanceLimits.CoverHeight)
                throw new InvalidDataException("Animated server cover dimensions exceed the limit.");
        }
        else if (codec.FrameCount > 1)
        {
            throw new InvalidDataException("Use GIF or WebP for animated server covers.");
        }

        return new ProfileAvatarContent(type, content);
    }
}
