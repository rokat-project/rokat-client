using System.Globalization;
using System.Text;
using System.Xml;
using SkiaSharp;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Checks external image metadata and SVG structure before third-party decoders allocate native image resources.</summary>
internal static class MarkdownImageLimits
{
    private const int MaximumSvgNodes = 10_000;
    private const int MaximumSvgDepth = 64;
    private const long MaximumDecodedSourcePixels = 16_000_000;

    public static byte[]? PrepareImage(byte[] bytes, string? mediaType, string url, int maximumBytes, out bool svg)
    {
        var prefix = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
        svg = string.Equals(mediaType, "image/svg+xml", StringComparison.OrdinalIgnoreCase) ||
              new Uri(url).AbsolutePath.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) ||
              prefix.Contains("<svg", StringComparison.OrdinalIgnoreCase);
        if (svg)
        {
            if (!IsSafeSvg(bytes, maximumBytes)) return null;
        }
        else
        {
            var prepared = PrepareRaster(bytes);
            if (prepared is null) return null;
            bytes = prepared;
        }

        return bytes;
    }

    private static byte[]? PrepareRaster(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null) return null;
        var info = codec.Info;
        // Accept ordinary 1080p/4K screenshots, while bounding a full decode even when the codec
        // cannot downsample directly. JPEG codecs can usually decode at a smaller native scale.
        if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height >
            Math.Min(FilePreviewLimits.MaximumSourcePixels, MaximumDecodedSourcePixels)) return null;
        if (info is { Width: <= FilePreviewLimits.MaximumDimension, Height: <= FilePreviewLimits.MaximumDimension })
            return bytes;
        var scale = (float)FilePreviewLimits.MaximumDimension / Math.Max(info.Width, info.Height);
        var dimensions = codec.GetScaledDimensions(scale);
        using var decoded = SKBitmap.Decode(codec,
            new SKImageInfo(dimensions.Width, dimensions.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (decoded is null) return null;
        var width = Math.Max(1, (int)Math.Round(info.Width * scale));
        var height = Math.Max(1, (int)Math.Round(info.Height * scale));
        using var resized = decoded.Resize(new SKImageInfo(width, height), new SKSamplingOptions(SKFilterMode.Linear));
        using var encoded = resized?.Encode(SKEncodedImageFormat.Png, 100);
        return encoded?.ToArray();
    }

    private static bool IsSafeSvg(byte[] bytes, int maximumBytes)
    {
        using var source = new MemoryStream(bytes, false);
        using var reader = XmlReader.Create(source, new XmlReaderSettings
        { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = maximumBytes });
        var nodes = 0;
        var rootSeen = false;
        while (reader.Read())
        {
            if (++nodes > MaximumSvgNodes || reader.Depth > MaximumSvgDepth ||
                reader.NodeType == XmlNodeType.ProcessingInstruction) return false;
            if (reader.NodeType != XmlNodeType.Element) continue;
            if (!rootSeen)
            {
                if (reader.LocalName != "svg") return false;
                rootSeen = true;
            }

            if (reader.LocalName is "script" or "foreignObject" || reader.AttributeCount > 64) return false;
            var isStyle = reader.LocalName == "style";
            var isRoot = reader.Depth == 0;
            if (reader.MoveToFirstAttribute())
            {
                do
                {
                    if (reader.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase) ||
                        HasExternalStyle(reader.Value)) return false;
                    if (reader.LocalName is "href" or "src" && !reader.Value.TrimStart().StartsWith('#')) return false;
                    if (isRoot && reader.LocalName is "width" or "height" && !IsBoundedSvgDimension(reader.Value))
                        return false;
                } while (reader.MoveToNextAttribute());

                reader.MoveToElement();
            }

            if (!isStyle) continue;

            using var style = reader.ReadSubtree();
            style.Read();
            if (HasExternalStyle(style.ReadElementContentAsString())) return false;
        }

        return rootSeen;
    }

    private static bool IsBoundedSvgDimension(string value)
    {
        var span = value.AsSpan().Trim();
        if (span.EndsWith("%", StringComparison.Ordinal))
            return double.TryParse(span[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var percent) &&
                   double.IsFinite(percent) && percent is > 0 and <= 100;
        if (span.EndsWith("px", StringComparison.OrdinalIgnoreCase)) span = span[..^2];
        return double.TryParse(span, NumberStyles.Float, CultureInfo.InvariantCulture, out var dimension) &&
               double.IsFinite(dimension) && dimension is > 0 and <= FilePreviewLimits.MaximumDimension;
    }

    private static bool HasExternalStyle(string value)
    {
        if (value.Contains('@') || value.Contains('\\')) return true;
        var remaining = value.AsSpan();
        while (remaining.IndexOf("url", StringComparison.OrdinalIgnoreCase) is var index && index >= 0)
        {
            remaining = remaining[(index + 3)..].TrimStart();
            if (remaining.IsEmpty || remaining[0] != '(') continue;
            remaining = remaining[1..].TrimStart();
            if (!remaining.IsEmpty && remaining[0] is '\'' or '"') remaining = remaining[1..].TrimStart();
            if (remaining.IsEmpty || remaining[0] != '#') return true;
        }

        return false;
    }
}
