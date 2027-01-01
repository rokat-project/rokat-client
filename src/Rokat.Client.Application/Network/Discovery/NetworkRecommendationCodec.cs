using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Rokat.Client.Application.Network.Discovery;

/// <summary>Encodes recommendation records without exposing profile identifiers.</summary>
public static class NetworkRecommendationCodec
{
    private const byte FormatVersion = 1;
    private const int VoteTagLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private static readonly byte[] ObfuscationKey = SHA256.HashData("Rokat.Network.Recommendation.v1"u8);

    /// <summary>Creates one opaque record for a candidate using the profile's transferable seed.</summary>
    public static byte[] Encode(Guid instanceId, string address, ReadOnlySpan<byte> profileSeed)
    {
        if (instanceId == Guid.Empty) throw new ArgumentException("A candidate instance is required.", nameof(instanceId));
        if (profileSeed.Length != 32) throw new ArgumentException("The recommendation seed must contain 32 bytes.", nameof(profileSeed));
        var origin = NormalizePublicOrigin(address);
        var originBytes = Encoding.UTF8.GetBytes(origin);
        if (originBytes.Length > ushort.MaxValue) throw new ArgumentException("The address is too long.", nameof(address));

        var id = instanceId.ToByteArray();
        var vote = ComputeVoteTag(instanceId, profileSeed);
        var plain = new byte[18 + originBytes.Length];
        id.CopyTo(plain, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(plain.AsSpan(16), checked((ushort)originBytes.Length));
        originBytes.CopyTo(plain.AsSpan(18));
        var nonceInput = new byte[plain.Length + vote.Length];
        plain.CopyTo(nonceInput, 0);
        vote.CopyTo(nonceInput, plain.Length);
        var nonce = SHA256.HashData(nonceInput)[..NonceLength];
        var cipher = new byte[plain.Length];
        var tag = new byte[TagLength];
        var associatedData = new byte[1 + vote.Length];
        associatedData[0] = FormatVersion;
        vote.CopyTo(associatedData, 1);
        using (var aes = new AesGcm(ObfuscationKey, TagLength)) aes.Encrypt(nonce, plain, cipher, tag, associatedData);
        var record = new byte[1 + NonceLength + cipher.Length + TagLength + VoteTagLength];
        record[0] = FormatVersion;
        nonce.CopyTo(record, 1);
        cipher.CopyTo(record, 1 + NonceLength);
        tag.CopyTo(record, 1 + NonceLength + cipher.Length);
        vote.CopyTo(record, 1 + NonceLength + cipher.Length + TagLength);
        return record;
    }

    /// <summary>Creates the stable per-profile vote tag for one candidate.</summary>
    public static byte[] ComputeVoteTag(Guid instanceId, ReadOnlySpan<byte> profileSeed)
    {
        if (instanceId == Guid.Empty) throw new ArgumentException("A candidate instance is required.", nameof(instanceId));
        if (profileSeed.Length != 32) throw new ArgumentException("The recommendation seed must contain 32 bytes.", nameof(profileSeed));
        Span<byte> voteInput = stackalloc byte[17];
        voteInput[0] = FormatVersion;
        instanceId.TryWriteBytes(voteInput[1..]);
        return HMACSHA256.HashData(profileSeed, voteInput);
    }

    /// <summary>Reads and validates one opaque record.</summary>
    public static bool TryDecode(ReadOnlySpan<byte> record, out NetworkRecommendation recommendation)
    {
        recommendation = default;
        if (record.Length < 1 + NonceLength + 18 + TagLength + VoteTagLength || record[0] != FormatVersion) return false;
        var cipherLength = record.Length - 1 - NonceLength - TagLength - VoteTagLength;
        var plain = new byte[cipherLength];
        var voteOffset = 1 + NonceLength + cipherLength + TagLength;
        try
        {
            using var aes = new AesGcm(ObfuscationKey, TagLength);
            var associatedData = new byte[1 + VoteTagLength];
            associatedData[0] = FormatVersion;
            record.Slice(voteOffset, VoteTagLength).CopyTo(associatedData.AsSpan(1));
            aes.Decrypt(record.Slice(1, NonceLength), record.Slice(1 + NonceLength, cipherLength),
                record.Slice(1 + NonceLength + cipherLength, TagLength), plain, associatedData);
        }
        catch (CryptographicException) { return false; }
        var originLength = BinaryPrimitives.ReadUInt16LittleEndian(plain.AsSpan(16));
        if (cipherLength != 18 + originLength) return false;
        var id = new Guid(plain.AsSpan(0, 16));
        if (id == Guid.Empty) return false;
        string origin;
        try { origin = new UTF8Encoding(false, true).GetString(plain.AsSpan(18, originLength)); }
        catch (DecoderFallbackException) { return false; }
        try { if (NormalizePublicOrigin(origin) != origin) origin = string.Empty; }
        catch (ArgumentException) { origin = string.Empty; }
        recommendation = new NetworkRecommendation(id, origin, [.. record.Slice(voteOffset, VoteTagLength)]);
        return true;
    }

    /// <summary>Computes the server-side replacement digest over length-prefixed records.</summary>
    public static byte[] ComputeDigest(IEnumerable<byte[]> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[4];
        foreach (var record in records)
        {
            ArgumentNullException.ThrowIfNull(record);
            BinaryPrimitives.WriteInt32LittleEndian(length, record.Length);
            hash.AppendData(length);
            hash.AppendData(record);
        }
        return hash.GetHashAndReset();
    }

    /// <summary>Returns a canonical public HTTP origin.</summary>
    public static string NormalizePublicOrigin(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            !ServerAddressPolicy.IsValidHttpOrigin(uri))
            throw new ArgumentException("The candidate must have a public HTTP(S) origin.", nameof(address));
        return uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
    }
}

/// <summary>A decoded recommendation record.</summary>
public readonly record struct NetworkRecommendation(Guid InstanceId, string Address, byte[] VoteTag);
