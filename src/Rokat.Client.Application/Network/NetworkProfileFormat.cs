using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Rokat.Client.Core.Connections;

namespace Rokat.Client.Application.Network;

/// <summary>Pairs the encoded copy with its compression-independent fingerprint for the current sync.</summary>
internal sealed record PackedNetworkProfile(byte[] Bytes, byte[] ContentHash);

/// <summary>Encodes independently versioned public fields, raw credentials and deduplicated original image bytes.</summary>
public static class NetworkProfileFormat
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const int MaxDecodedBytes = 64 * 1024 * 1024;
    private const int MaxFieldBytes = 16 * 1024 * 1024;
    private const int MaximumEncoded = NetworkProtection.MaximumPayload - 32;

    public static byte[] Pack(NetworkDocument profile, bool compress = true) => Encode(profile, compress, default);

    internal static PackedNetworkProfile PackSnapshot(NetworkDocument profile)
    {
        var digest = new byte[SHA256.HashSizeInBytes];
        return new PackedNetworkProfile(Encode(profile, true, digest), digest);
    }

    private static byte[] Encode(NetworkDocument profile, bool compress, Span<byte> digest)
    {
        profile.Validate();
        ValidateIdentityKeys(profile);
        using var fieldStream = new MemoryStream();
        using (var fields = new BinaryWriter(fieldStream, Utf8, true)) WriteFields(profile, fields);
        var length = checked((int)fieldStream.Length);
        if (length > MaxFieldBytes) throw new InvalidDataException("Too much profile text.");
        var plain = fieldStream.GetBuffer().AsSpan(0, length);
        using var credentials = new MemoryStream();
        try
        {
            using (var writer = new BinaryWriter(credentials, Utf8, leaveOpen: true))
                WriteCredentials(profile, writer);

            const int headerSize = 4 + sizeof(byte) + 2 * sizeof(int);
            var fixedSize = headerSize + credentials.Length + sizeof(int) +
                            profile.Images.Values.Sum(image => sizeof(int) + (long)image.Length);
            if (fixedSize >= MaximumEncoded) throw new InvalidDataException("The profile exceeds the request limit.");
            var budget = MaximumEncoded - (int)fixedSize;
            var smaller = compress && length > 1 ? new byte[Math.Min(budget, length - 1)] : [];
            var stored = 0;
            // Keep the 64 KiB window on the common path. A larger window can still fit a near-limit copy.
            var packed = smaller.Length > 0 &&
                         (BrotliEncoder.TryCompress(plain, smaller, out stored, quality: 5, window: 16) ||
                          length > budget && BrotliEncoder.TryCompress(plain, smaller, out stored, quality: 5, window: 22));
            if (!packed && length > budget) throw new InvalidDataException("The profile exceeds the request limit.");

            var block = packed ? smaller.AsSpan(0, stored) : plain;
            var bytes = new byte[(int)fixedSize + block.Length];
            using var result = new MemoryStream(bytes, writable: true);
            using var output = new BinaryWriter(result, Utf8);
            output.Write("RNF2"u8);
            output.Write((byte)(packed ? 1 : 0));
            output.Write(length);
            output.Write(block.Length);
            output.Write(block);
            var tailOffset = (int)result.Position;
            output.Write(credentials.GetBuffer().AsSpan(0, (int)credentials.Length));
            output.Write(profile.Images.Count);
            foreach (var image in profile.Images.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                output.Write(image.Value.Length);
                output.Write(image.Value);
            }
            HashContent(plain, bytes.AsSpan(tailOffset), digest);
            return bytes;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(credentials.GetBuffer().AsSpan(0, (int)credentials.Length));
        }
    }

    private static void WriteCredentials(NetworkDocument profile, BinaryWriter writer)
    {
        writer.Write(profile.VoteSeed);
        writer.Write(profile.Authorities.Count);
        foreach (var (id, authority) in profile.Authorities.OrderBy(pair => pair.Key))
        {
            writer.Write(id.ToByteArray());
            writer.Write(authority.UserId.ToByteArray());
            WriteString(writer, authority.ProfileSecret);
            WriteString(writer, authority.IdentityKey);
            if (writer.BaseStream.Length > MaximumEncoded) throw new InvalidDataException("Too many profile credentials.");
        }
    }

    /// <summary>Checks structure only after authentication. No local files or application state are touched here.</summary>
    public static NetworkDocument Unpack(byte[] bytes) => Decode(bytes, default);

    internal static NetworkDocument Unpack(byte[] bytes, out byte[] contentHash)
    {
        contentHash = new byte[SHA256.HashSizeInBytes];
        return Decode(bytes, contentHash);
    }

    private static NetworkDocument Decode(byte[] bytes, Span<byte> digest)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length is < 53 or > MaximumEncoded) throw new InvalidDataException("Invalid profile size.");
        try
        {
            using var input = new MemoryStream(bytes, writable: false);
            using var reader = new BinaryReader(input, Utf8);
            if (!Read(reader, 4).AsSpan().SequenceEqual("RNF2"u8)) throw new InvalidDataException("Unknown profile format.");
            var encoding = reader.ReadByte();
            var decoded = Count(reader, MaxFieldBytes);
            var stored = Count(reader, MaxFieldBytes);
            if (stored > decoded || encoding > 1 || (encoding == 0 ? stored != decoded : stored >= decoded) ||
                decoded + bytes.Length - stored > MaxDecodedBytes)
                throw new InvalidDataException("Invalid profile block sizes.");
            var block = Read(reader, stored);
            if (encoding == 1)
            {
                var result = new byte[decoded];
                using var decoder = new BrotliDecoder();
                if (decoder.Decompress(block, result, out var consumed, out var written) != OperationStatus.Done ||
                    written != decoded || consumed != stored)
                    throw new InvalidDataException("Invalid compressed profile.");
                block = result;
            }

            var tailOffset = checked((int)input.Position);
            var profile = new NetworkDocument(Read(reader, 32));
            using (var fields = new BinaryReader(new MemoryStream(block, writable: false), Utf8))
                ReadFields(profile, fields);
            var count = Count(reader, NetworkDocument.MaximumConnections);
            for (var i = 0; i < count; i++)
            {
                var id = ReadId(reader);
                var authority = new NetworkAuthority(ReadId(reader), ReadString(reader), ReadString(reader));
                if (!profile.Authorities.TryAdd(id, authority))
                    throw new InvalidDataException("Duplicate server in profile.");
            }
            count = Count(reader, NetworkDocument.MaximumImages);
            for (var i = 0; i < count; i++)
            {
                var image = Read(reader, Count(reader, ProfileConstants.MaximumBannerUploadBytes));
                if (image.Length == 0 || !profile.Images.TryAdd(Convert.ToHexString(SHA256.HashData(image)), image))
                    throw new InvalidDataException("Invalid profile image entry.");
            }
            if (input.Position != input.Length) throw new InvalidDataException("Trailing data in profile.");
            profile.Validate();
            ValidateIdentityKeys(profile);
            if (profile.Images.Count != count) throw new InvalidDataException("Unreferenced profile image.");
            HashContent(block, bytes.AsSpan(tailOffset), digest);
            return profile;
        }
        catch (Exception exception) when (exception is EndOfStreamException or ArgumentException or FormatException or
                                             OverflowException or System.Text.Json.JsonException)
        {
            throw new InvalidDataException("Invalid Network profile.", exception);
        }
    }

    private static void ValidateIdentityKeys(NetworkDocument profile)
    {
        foreach (var authority in profile.Authorities.Values)
            PasswordCredentialStore.ValidateProfileIdentity(authority.IdentityKey);
    }

    // Hash the decoded fields and the entire credential/image tail without allocating another full profile.
    // Compression parameters and the decision to store a block verbatim are local encoding choices.
    private static void HashContent(ReadOnlySpan<byte> fields, ReadOnlySpan<byte> tail, Span<byte> destination)
    {
        if (destination.IsEmpty) return;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(length, fields.Length);
        hash.AppendData(length);
        hash.AppendData(fields);
        hash.AppendData(tail);
        hash.GetHashAndReset(destination);
    }

    private static void WriteFields(NetworkDocument profile, BinaryWriter writer)
    {
        var strings = new Dictionary<string, int>(StringComparer.Ordinal);
        var ordered = profile.Fields.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
        long bytes = 0;
        foreach (var (key, field) in ordered)
        {
            Intern(key);
            if (field.Text is not null) Intern(field.Text);
        }
        writer.Write(strings.Count);
        foreach (var word in strings.Keys) WriteString(writer, word);
        writer.Write(ordered.Length);
        foreach (var (key, field) in ordered)
        {
            writer.Write(strings[key]);
            writer.Write(field.Text is null ? -1 : strings[field.Text]);
            writer.Write(field.Clock);
            writer.Write(field.Author.ToByteArray());
            writer.Write(field.Epoch);
        }
        return;

        void Intern(string value)
        {
            if (!strings.TryAdd(value, strings.Count)) return;
            bytes += Utf8.GetByteCount(value) + sizeof(int);
            if (bytes > MaxFieldBytes) throw new InvalidDataException("Too much profile text.");
        }
    }

    private static void ReadFields(NetworkDocument profile, BinaryReader reader)
    {
        var strings = new string[Count(reader, 2 * NetworkDocument.MaximumFields)];
        for (var i = 0; i < strings.Length; i++) strings[i] = ReadString(reader);
        var count = Count(reader, NetworkDocument.MaximumFields);
        long expanded = 0;
        for (var i = 0; i < count; i++)
        {
            var key = Count(reader, strings.Length - 1);
            var value = reader.ReadInt32();
            if (value < -1 || value >= strings.Length) throw new InvalidDataException("Bad string reference.");
            var text = value < 0 ? null : strings[value];
            expanded += strings[key].Length + (text?.Length ?? 0);
            if (expanded > MaxDecodedBytes / 2) throw new InvalidDataException("Excessive field expansion.");
            profile.AddField(strings[key], new NetworkValue(text, reader.ReadInt64(), ReadId(reader), reader.ReadInt64()));
        }
        if (reader.BaseStream.Position != reader.BaseStream.Length)
            throw new InvalidDataException("Trailing fields in profile.");
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        var size = Utf8.GetByteCount(value);
        if (size > NetworkDocument.MaximumStringBytes) throw new InvalidDataException("Field length exceeded.");
        writer.Write(size);
        writer.Write(Utf8.GetBytes(value));
    }

    private static Guid ReadId(BinaryReader reader)
    {
        var id = new Guid(Read(reader, 16));
        return id != Guid.Empty ? id : throw new InvalidDataException("Invalid Network identifier.");
    }

    private static string ReadString(BinaryReader reader) =>
        Utf8.GetString(Read(reader, Count(reader, NetworkDocument.MaximumStringBytes)));

    private static int Count(BinaryReader reader, int max)
    {
        var count = reader.ReadInt32();
        return count >= 0 && count <= max ? count : throw new InvalidDataException("Invalid entry count.");
    }

    private static byte[] Read(BinaryReader reader, int length)
    {
        if (length < 0 || reader.BaseStream.Length - reader.BaseStream.Position < length)
            throw new InvalidDataException("Truncated Network profile.");
        return reader.ReadBytes(length);
    }
}
