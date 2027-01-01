using System.Buffers.Binary;

namespace Rokat.Client.Core.Files;

/// <summary>Optional tags and embedded artwork from an audio file.</summary>
public sealed record AudioMetadata(string? Title, string? Artist, byte[]? Artwork);

/// <summary>Reads bounded audio tags through authorized ranges without opening a playback stream.</summary>
public static partial class AudioMetadataReader
{
    private const int MaximumArtwork = 2 * 1024 * 1024;
    private const int MaximumTag = MaximumArtwork + 1024 * 1024;
    private const int MaximumRange = FilePlaybackStream.MaximumRangeBytes;
    private static readonly AudioMetadata Empty = new(null, null, null);

    /// <summary>Reads supported tags, returning empty metadata for unsupported or malformed files.</summary>
    public static async Task<AudioMetadata> ReadAsync(long length,
        Func<long, Memory<byte>, CancellationToken, Task<int>> readRange, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(readRange);
        token.ThrowIfCancellationRequested();
        if (length < 12) return Empty;
        var reader = new RangeReader(length, readRange, token);
        try
        {
            var header = await reader.ReadAsync(0, 12).ConfigureAwait(false);
            if (header.AsSpan(0, 3).SequenceEqual("ID3"u8))
                return await ReadId3Async(reader, header).ConfigureAwait(false);
            if (header.AsSpan(0, 4).SequenceEqual("fLaC"u8))
                return await ReadFlacAsync(reader).ConfigureAwait(false);
            if (header.AsSpan(0, 4).SequenceEqual("OggS"u8))
                return await ReadOggAsync(reader).ConfigureAwait(false);
            if (header.AsSpan(4, 4).SequenceEqual("ftyp"u8))
                return await ReadMp4Async(reader).ConfigureAwait(false);
            if (header.AsSpan(0, 4).SequenceEqual("RIFF"u8) && header.AsSpan(8, 4).SequenceEqual("WAVE"u8))
                return await ReadWaveAsync(reader).ConfigureAwait(false);
            return Empty;
        }
        catch (MalformedTagsException)
        {
            return Empty;
        }
    }

    private sealed class MalformedTagsException : Exception { }

    /// <summary>Limits both network traffic and request count, including seeks over large media payloads.</summary>
    private sealed class RangeReader(long length, Func<long, Memory<byte>, CancellationToken, Task<int>> read,
        CancellationToken token)
    {
        private const long MaximumBytes = 8L * 1024 * 1024;
        private const int MaximumRequests = 192;
        private long _bytes;
        private int _requests;
        public long Length => length;

        public async Task<byte[]> ReadAsync(long offset, int count)
        {
            token.ThrowIfCancellationRequested();
            if (offset < 0 || count < 0 || offset > length - count || count > MaximumTag ||
                _bytes + count > MaximumBytes)
                throw new MalformedTagsException();
            var buffer = new byte[count];
            var position = 0;
            while (position < count)
            {
                token.ThrowIfCancellationRequested();
                if (++_requests > MaximumRequests) throw new MalformedTagsException();
                var size = Math.Min(MaximumRange, count - position);
                var actual = await read(offset + position, buffer.AsMemory(position, size), token).ConfigureAwait(false);
                if (actual != size) throw new EndOfStreamException("The audio range was incomplete.");
                _bytes += actual;
                position += actual;
            }
            return buffer;
        }
    }

    private static string? CleanText(string value)
    {
        var text = value.Trim('\0', '\uFEFF', ' ', '\r', '\n', '\t');
        if (text.Length is 0 or > 1024) return null;
        return text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029' or >= '\u202A' and <= '\u202E')
            ? null : text;
    }

    private static byte[]? ImageBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 4 or > MaximumArtwork) return null;
        // Only accept raster formats supported by the client image decoder.
        var jpeg = bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff;
        var png = bytes.Length >= 8 && bytes[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        return jpeg || png ? bytes.ToArray() : null;
    }

    private static int Synchsafe(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 4 || (bytes[0] | bytes[1] | bytes[2] | bytes[3]) >= 128)
            throw new MalformedTagsException();
        return (bytes[0] << 21) | (bytes[1] << 14) | (bytes[2] << 7) | bytes[3];
    }

    private static int BigInt(ReadOnlySpan<byte> bytes)
    {
        var value = BinaryPrimitives.ReadUInt32BigEndian(bytes);
        return value <= int.MaxValue ? (int)value : throw new MalformedTagsException();
    }
}
