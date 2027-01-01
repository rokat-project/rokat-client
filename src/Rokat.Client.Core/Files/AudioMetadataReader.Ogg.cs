using System.Buffers.Binary;
using System.Text;

namespace Rokat.Client.Core.Files;

public static partial class AudioMetadataReader
{
    private static async Task<AudioMetadata> ReadOggAsync(RangeReader reader)
    {
        long offset = 0;
        uint? serial = null;
        var packet = 0;
        using var data = new MemoryStream();
        while (offset <= reader.Length - 27)
        {
            var header = await reader.ReadAsync(offset, 27).ConfigureAwait(false);
            if (!header.AsSpan(0, 4).SequenceEqual("OggS"u8) || header[4] != 0) return Empty;
            var pageSerial = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(14));
            serial ??= pageSerial;
            if (serial != pageSerial) return Empty;
            var segments = await reader.ReadAsync(offset + 27, header[26]).ConfigureAwait(false);
            var size = 0;
            foreach (var segment in segments) size += segment;
            offset += 27 + segments.Length;
            if (size > reader.Length - offset) return Empty;
            var page = await reader.ReadAsync(offset, size).ConfigureAwait(false);
            var position = 0;
            foreach (var segment in segments)
            {
                if (data.Length + segment > MaximumTag) return Empty;
                data.Write(page, position, segment);
                position += segment;
                if (segment == 255) continue;
                if (packet++ == 0)
                {
                    var identification = data.ToArray();
                    if (!identification.AsSpan().StartsWith("OpusHead"u8) &&
                        !identification.AsSpan().StartsWith("\x01vorbis"u8)) return Empty;
                    data.SetLength(0);
                }
                else return ParseOggComments(data.ToArray());
            }
            offset += size;
        }
        return Empty;
    }

    private static AudioMetadata ParseOggComments(ReadOnlySpan<byte> packet)
    {
        var position = packet.StartsWith("OpusTags"u8) ? 8 :
            packet.StartsWith("\x03vorbis"u8) ? 7 : -1;
        if (position < 0) return Empty;
        Skip(packet, ref position, ReadLittleLength(packet, ref position));
        var count = ReadLittleLength(packet, ref position);
        if (count > 4096) throw new MalformedTagsException();
        string? title = null, artist = null;
        byte[]? artwork = null;
        for (var i = 0; i < count; i++)
        {
            var length = ReadLittleLength(packet, ref position);
            if (length > packet.Length - position) throw new MalformedTagsException();
            var entry = packet.Slice(position, length);
            position += length;
            var separator = entry.IndexOf((byte)'=');
            if (separator <= 0 || separator > 64) continue;
            var key = Encoding.ASCII.GetString(entry[..separator]);
            var value = entry[(separator + 1)..];
            if (value.Length <= 4096 && key.Equals("TITLE", StringComparison.OrdinalIgnoreCase))
                title ??= CleanText(Encoding.UTF8.GetString(value));
            else if (value.Length <= 4096 && key.Equals("ARTIST", StringComparison.OrdinalIgnoreCase))
                artist ??= CleanText(Encoding.UTF8.GetString(value));
            else if (artwork is null && key.Equals("METADATA_BLOCK_PICTURE", StringComparison.OrdinalIgnoreCase) &&
                     value.Length <= (MaximumTag / 3 * 4))
            {
                try
                {
                    var picture = Convert.FromBase64String(Encoding.ASCII.GetString(value));
                    artwork = ParseFlacPicture(picture).Image;
                }
                catch (FormatException) { }
                catch (MalformedTagsException) { }
            }
        }
        return new AudioMetadata(title, artist, artwork);
    }
}
