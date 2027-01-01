using SkiaSharp;

namespace Rokat.Desktop.Services.Images;

/// <summary>Reads image content within its upload budget before any decoder can allocate pixel buffers.</summary>
internal static class ImageContentReader
{
    /// <summary>Maps the supported server artwork formats to their wire content types.</summary>
    public static string? ServerContentType(SKEncodedImageFormat format) => format switch
    {
        SKEncodedImageFormat.Png => "image/png",
        SKEncodedImageFormat.Jpeg => "image/jpeg",
        SKEncodedImageFormat.Webp => "image/webp",
        SKEncodedImageFormat.Gif => "image/gif",
        _ => null
    };

    public static async Task<byte[]> ReadAsync(Stream source, int maximumBytes, CancellationToken token)
    {
        using var output = new MemoryStream();
        var buffer = new byte[16384];
        int count;
        while ((count = await source.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (output.Length + count > maximumBytes)
                throw new InvalidDataException("Image content exceeds the upload limit.");
            output.Write(buffer, 0, count);
        }

        token.ThrowIfCancellationRequested();
        return output.ToArray();
    }
}
