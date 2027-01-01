using System.Text;

namespace Rokat.Client.Core.Files;

public static partial class AudioMetadataReader
{
    private static async Task<AudioMetadata> ReadId3Async(RangeReader reader, byte[] header)
    {
        var version = header[3];
        if (version is not (3 or 4)) return Empty;
        var size = Synchsafe(header.AsSpan(6, 4));
        if (size > MaximumTag || size > reader.Length - 10) return Empty;
        var bytes = await reader.ReadAsync(10, size).ConfigureAwait(false);
        return ParseId3(bytes, version, header[5]);
    }

    private static AudioMetadata ParseId3(byte[] bytes, byte version, byte flags)
    {
        // In v2.3 unsynchronization applies to the whole tag. In v2.4 it applies per frame.
        if (version == 3 && (flags & 0x80) != 0) bytes = RemoveUnsynchronization(bytes);
        var position = 0;
        if ((flags & 0x40) != 0)
        {
            if (bytes.Length < 4) return Empty;
            var extended = version == 4 ? Synchsafe(bytes) : BigInt(bytes);
            if (version == 3 && extended > bytes.Length - 4) return Empty;
            position = version == 4 ? extended : extended + 4;
            if (position < 4 || position > bytes.Length) return Empty;
        }
        string? title = null, artist = null;
        byte[]? artwork = null;
        var frontCover = false;
        while (position <= bytes.Length - 10)
        {
            var frame = bytes.AsSpan(position, 10);
            if (!IsFrameId(frame[..4])) break; // padding or a v2.4 footer
            var id = Encoding.ASCII.GetString(frame[..4]);
            var size = version == 4 ? Synchsafe(frame[4..8]) : BigInt(frame[4..8]);
            var formatFlags = frame[9];
            position += 10;
            if (size > bytes.Length - position) break;
            var value = bytes.AsSpan(position, size);
            position += size;
            if (id is not ("TIT2" or "TPE1" or "APIC") || size == 0) continue;
            // Compression, encryption, grouping and data-length indicators require other decoders.
            if (version == 3 ? (formatFlags & 0xe0) != 0 : (formatFlags & 0x4d) != 0) continue;
            if (version == 4 && ((flags & 0x80) != 0 || (formatFlags & 0x02) != 0))
                value = RemoveUnsynchronization(value);
            if (value.Length < 2) continue;
            if (id == "TIT2") title ??= DecodeId3Text(value[0], value[1..]);
            else if (id == "TPE1") artist ??= DecodeId3Text(value[0], value[1..]);
            else if (!frontCover)
            {
                var (kind, image) = ReadPicture(value);
                if (image is not null && (artwork is null || kind == 3))
                {
                    artwork = image;
                    frontCover = kind == 3;
                }
            }
        }
        return new AudioMetadata(title, artist, artwork);
    }

    private static string? DecodeId3Text(byte encoding, ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > 4096) return null;
        string value;
        switch (encoding)
        {
            case 0: value = Encoding.Latin1.GetString(bytes); break;
            case 1:
                if (bytes.Length < 2) return null;
                value = bytes[0] == 0xfe && bytes[1] == 0xff
                    ? Encoding.BigEndianUnicode.GetString(bytes[2..])
                    : Encoding.Unicode.GetString(bytes[0] == 0xff && bytes[1] == 0xfe ? bytes[2..] : bytes);
                break;
            case 2: value = Encoding.BigEndianUnicode.GetString(bytes); break;
            case 3: value = Encoding.UTF8.GetString(bytes); break;
            default: return null;
        }
        var end = value.IndexOf('\0');
        return CleanText(end < 0 ? value : value[..end]);
    }

    private static bool IsFrameId(ReadOnlySpan<byte> id)
    {
        foreach (var b in id)
            if (b is not (>= (byte)'A' and <= (byte)'Z') and not (>= (byte)'0' and <= (byte)'9'))
                return false;
        return true;
    }

    private static (int Kind, byte[]? Image) ReadPicture(ReadOnlySpan<byte> value)
    {
        var encoding = value[0];
        if (encoding > 3) return (0, null);
        var mimeEnd = value[1..].IndexOf((byte)0);
        if (mimeEnd < 0) return (0, null);
        // A linked APIC contains a URL, which must never be fetched.
        if (value.Slice(1, mimeEnd).SequenceEqual("-->"u8)) return (0, null);
        var position = mimeEnd + 3; // encoding, MIME terminator and picture type
        if (position > value.Length) return (0, null);
        var kind = value[position - 1];
        if (encoding is 1 or 2)
        {
            while (position <= value.Length - 2 && (value[position] != 0 || value[position + 1] != 0))
                position += 2;
            if (position > value.Length - 2) return (kind, null);
            position += 2;
        }
        else
        {
            var end = value[position..].IndexOf((byte)0);
            if (end < 0) return (kind, null);
            position += end + 1;
        }
        return (kind, ImageBytes(value[position..]));
    }

    private static byte[] RemoveUnsynchronization(ReadOnlySpan<byte> bytes)
    {
        var result = new byte[bytes.Length];
        var count = 0;
        for (var i = 0; i < bytes.Length; i++)
        {
            result[count++] = bytes[i];
            if (bytes[i] == 0xff && i + 1 < bytes.Length && bytes[i + 1] == 0) i++;
        }
        return result[..count];
    }
}
