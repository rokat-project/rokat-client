using System.Buffers.Binary;
using System.Text;

namespace Rokat.Client.Core.Files;

public static partial class AudioMetadataReader
{
    private static async Task<AudioMetadata> ReadFlacAsync(RangeReader reader)
    {
        string? title = null, artist = null;
        byte[]? artwork = null;
        var frontCover = false;
        long offset = 4;
        while (offset <= reader.Length - 4)
        {
            var header = await reader.ReadAsync(offset, 4).ConfigureAwait(false);
            var last = (header[0] & 0x80) != 0;
            var type = header[0] & 0x7f;
            var size = (header[1] << 16) | (header[2] << 8) | header[3];
            offset += 4;
            if (size > reader.Length - offset) throw new MalformedTagsException();
            if (type == 4 && size <= MaximumTag - MaximumArtwork)
            {
                var comments = await reader.ReadAsync(offset, size).ConfigureAwait(false);
                ParseComments(comments, ref title, ref artist);
            }
            else if (type == 6 && !frontCover && size <= MaximumTag)
            {
                var picture = await reader.ReadAsync(offset, size).ConfigureAwait(false);
                var (kind, image) = ParseFlacPicture(picture);
                if (image is not null && (artwork is null || kind == 3))
                {
                    artwork = image;
                    frontCover = kind == 3;
                }
            }
            offset += size;
            if (last) break;
        }
        return new AudioMetadata(title, artist, artwork);
    }

    private static void ParseComments(ReadOnlySpan<byte> bytes, ref string? title, ref string? artist)
    {
        var position = 0;
        var vendor = ReadLittleLength(bytes, ref position);
        Skip(bytes, ref position, vendor);
        var count = ReadLittleLength(bytes, ref position);
        if (count > 4096) throw new MalformedTagsException();
        for (var i = 0; i < count; i++)
        {
            var size = ReadLittleLength(bytes, ref position);
            if (size > bytes.Length - position) throw new MalformedTagsException();
            var entry = bytes.Slice(position, size);
            position += size;
            if (size > 4096) continue;
            var separator = entry.IndexOf((byte)'=');
            if (separator <= 0) continue;
            var key = Encoding.ASCII.GetString(entry[..separator]);
            if (key.Equals("TITLE", StringComparison.OrdinalIgnoreCase))
                title ??= CleanText(Encoding.UTF8.GetString(entry[(separator + 1)..]));
            else if (key.Equals("ARTIST", StringComparison.OrdinalIgnoreCase))
                artist ??= CleanText(Encoding.UTF8.GetString(entry[(separator + 1)..]));
        }
    }

    private static (int Kind, byte[]? Image) ParseFlacPicture(ReadOnlySpan<byte> bytes)
    {
        var position = 0;
        var kind = ReadBigLength(bytes, ref position);
        Skip(bytes, ref position, ReadBigLength(bytes, ref position));
        Skip(bytes, ref position, ReadBigLength(bytes, ref position));
        Skip(bytes, ref position, 16); // width, height, depth and indexed color count
        var size = ReadBigLength(bytes, ref position);
        if (size > bytes.Length - position) throw new MalformedTagsException();
        return (kind, ImageBytes(bytes.Slice(position, size)));
    }

    private static int ReadLittleLength(ReadOnlySpan<byte> bytes, ref int position)
    {
        if (position > bytes.Length - 4) throw new MalformedTagsException();
        var value = BinaryPrimitives.ReadUInt32LittleEndian(bytes[position..]);
        position += 4;
        return value <= int.MaxValue ? (int)value : throw new MalformedTagsException();
    }

    private static int ReadBigLength(ReadOnlySpan<byte> bytes, ref int position)
    {
        if (position > bytes.Length - 4) throw new MalformedTagsException();
        var value = BigInt(bytes[position..]);
        position += 4;
        return value;
    }

    private static void Skip(ReadOnlySpan<byte> bytes, ref int position, int size)
    {
        if (size < 0 || size > bytes.Length - position) throw new MalformedTagsException();
        position += size;
    }
}
