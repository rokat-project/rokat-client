using System.Globalization;

namespace Rokat.GameActivity.Catalog;

/// <summary>Reads a sorted, fixed-width index without loading or decoding the WebP payloads upfront.</summary>
internal static class GameIconArchive
{
    // Little endian: magic, count, then (application ID, offset, length, 16-byte source hash) per game.
    public const uint Magic = 0x31494752; // RGI1
    public const int HeaderSize = 8;
    public const int EntrySize = 32;
    public const int MaximumIconBytes = 16 * 1024;

    public static bool TryParseId(string? id, out ulong value) =>
        ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value != 0 &&
        id == value.ToString(CultureInfo.InvariantCulture);

    public static int ReadCount(BinaryReader reader)
    {
        if (reader.ReadUInt32() != Magic) throw new InvalidDataException("Invalid game icon archive.");
        int count = reader.ReadInt32();
        if (count is < 0 or > CatalogEntry.MaximumEntries ||
            HeaderSize + count * EntrySize > reader.BaseStream.Length)
            throw new InvalidDataException("Invalid game icon index.");
        return count;
    }

    public static byte[] ReadImage(BinaryReader reader, int count, int offset, int length)
    {
        var stream = reader.BaseStream;
        if (length is <= 0 or > MaximumIconBytes || offset < HeaderSize + count * EntrySize ||
            offset > stream.Length - length) throw new InvalidDataException("Invalid icon range.");
        stream.Position = offset;
        var bytes = new byte[length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    public static Stream? Open(Stream stream, ulong id)
    {
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        var count = ReadCount(reader);
        var left = 0;
        var right = count - 1;
        while (left <= right)
        {
            var middle = (left + right) / 2;
            stream.Position = HeaderSize + middle * EntrySize;
            var current = reader.ReadUInt64();
            if (id < current) right = middle - 1;
            else if (id > current) left = middle + 1;
            else
            {
                var bytes = ReadImage(reader, count, reader.ReadInt32(), reader.ReadInt32());
                return new MemoryStream(bytes, writable: false);
            }
        }

        return null;
    }
}
