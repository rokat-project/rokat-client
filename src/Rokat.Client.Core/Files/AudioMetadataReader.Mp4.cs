using System.Buffers.Binary;
using System.Text;

namespace Rokat.Client.Core.Files;

public static partial class AudioMetadataReader
{
    private readonly record struct Atom(long Content, long End, string Type);

    private static async Task<AudioMetadata> ReadMp4Async(RangeReader reader)
    {
        string? title = null, artist = null;
        byte[]? artwork = null;
        await VisitAsync(0, reader.Length, 0).ConfigureAwait(false);
        return new AudioMetadata(title, artist, artwork);

        async Task VisitAsync(long start, long end, int level)
        {
            for (var offset = start; offset <= end - 8;)
            {
                var atom = await ReadAtomAsync(reader, offset, end).ConfigureAwait(false);
                if (level == 0 && atom.Type == "moov" || level == 1 && atom.Type == "udta")
                    await VisitAsync(atom.Content, atom.End, level + 1).ConfigureAwait(false);
                else if (level is 1 or 2 && atom.Type == "meta" && atom.End - atom.Content >= 4)
                    await VisitAsync(atom.Content + 4, atom.End, 3).ConfigureAwait(false);
                else if (level == 3 && atom.Type == "ilst")
                    await VisitAsync(atom.Content, atom.End, 4).ConfigureAwait(false);
                else if (level == 4 && atom.Type is "©nam" or "©ART" or "aART" or "covr")
                {
                    for (var child = atom.Content; child <= atom.End - 8;)
                    {
                        var data = await ReadAtomAsync(reader, child, atom.End).ConfigureAwait(false);
                        var size = data.End - data.Content - 8;
                        if (data.Type == "data" && size is > 0 and <= MaximumArtwork &&
                            (atom.Type == "covr" ? artwork is null : size <= 4096))
                        {
                            // The data atom begins with type/flags and locale.
                            var value = await reader.ReadAsync(data.Content + 8, (int)size).ConfigureAwait(false);
                            switch (atom.Type)
                            {
                                case "©nam": title ??= CleanText(Encoding.UTF8.GetString(value)); break;
                                case "©ART": artist = CleanText(Encoding.UTF8.GetString(value)) ?? artist; break;
                                case "aART": artist ??= CleanText(Encoding.UTF8.GetString(value)); break;
                                case "covr": artwork ??= ImageBytes(value); break;
                            }
                        }
                        child = data.End;
                    }
                }
                offset = atom.End;
            }
        }
    }

    private static async Task<Atom> ReadAtomAsync(RangeReader reader, long offset, long end)
    {
        var header = await reader.ReadAsync(offset, 8).ConfigureAwait(false);
        long size = BinaryPrimitives.ReadUInt32BigEndian(header);
        var type = Encoding.Latin1.GetString(header, 4, 4);
        var headerSize = 8;
        if (size == 1)
        {
            if (end - offset < 16) throw new MalformedTagsException();
            var extended = await reader.ReadAsync(offset + 8, 8).ConfigureAwait(false);
            var wide = BinaryPrimitives.ReadUInt64BigEndian(extended);
            if (wide > long.MaxValue) throw new MalformedTagsException();
            size = (long)wide;
            headerSize = 16;
        }
        else if (size == 0) size = end - offset;
        if (size < headerSize || size > end - offset) throw new MalformedTagsException();
        return new Atom(offset + headerSize, offset + size, type);
    }
}
