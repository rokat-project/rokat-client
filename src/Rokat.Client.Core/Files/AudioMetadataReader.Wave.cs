using System.Buffers.Binary;
using System.Text;

namespace Rokat.Client.Core.Files;

public static partial class AudioMetadataReader
{
    private static async Task<AudioMetadata> ReadWaveAsync(RangeReader reader)
    {
        string? title = null, artist = null;
        byte[]? artwork = null;
        long offset = 12;
        while (offset <= reader.Length - 8)
        {
            var header = await reader.ReadAsync(offset, 8).ConfigureAwait(false);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
            offset += 8;
            if (size > reader.Length - offset) throw new MalformedTagsException();
            if (header.AsSpan(0, 4).SequenceEqual("LIST"u8) && size is >= 4 and <= 65536)
            {
                var list = await reader.ReadAsync(offset, (int)size).ConfigureAwait(false);
                ParseWaveInfo(list, ref title, ref artist);
            }
            else if ((header.AsSpan(0, 4).SequenceEqual("id3 "u8) ||
                      header.AsSpan(0, 4).SequenceEqual("ID3 "u8)) && size is >= 10 and <= MaximumTag)
            {
                var data = await reader.ReadAsync(offset, (int)size).ConfigureAwait(false);
                if (data.AsSpan(0, 3).SequenceEqual("ID3"u8) && data[3] is 3 or 4)
                {
                    var length = Synchsafe(data.AsSpan(6, 4));
                    if (length <= data.Length - 10)
                    {
                        var tags = ParseId3(data.AsSpan(10, length).ToArray(), data[3], data[5]);
                        title = tags.Title ?? title;
                        artist = tags.Artist ?? artist;
                        artwork = tags.Artwork ?? artwork;
                    }
                }
            }
            offset += size + (long)(size & 1);
        }
        return new AudioMetadata(title, artist, artwork);
    }

    private static void ParseWaveInfo(ReadOnlySpan<byte> bytes, ref string? title, ref string? artist)
    {
        if (!bytes[..4].SequenceEqual("INFO"u8)) return;
        for (var offset = 4; offset <= bytes.Length - 8;)
        {
            var kind = bytes.Slice(offset, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(offset + 4)..]);
            offset += 8;
            if (size > bytes.Length - offset) throw new MalformedTagsException();
            if (size <= 4096)
            {
                var value = CleanText(Encoding.UTF8.GetString(bytes.Slice(offset, (int)size)));
                if (kind.SequenceEqual("INAM"u8)) title ??= value;
                else if (kind.SequenceEqual("IART"u8)) artist ??= value;
            }
            if (size + (size & 1L) > bytes.Length - offset) break;
            offset += (int)(size + (size & 1L));
        }
    }
}
