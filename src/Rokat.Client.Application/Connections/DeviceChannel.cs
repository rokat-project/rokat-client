using System.Security.Cryptography;
using System.Text;

namespace Rokat.Client.Application.Connections;

/// <summary>Establishes an ephemeral P-256 secret bound to the exact endpoints of one exchange.</summary>
internal sealed class DeviceKeyAgreement : IDisposable
{
    private readonly ECDiffieHellman _private = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    internal string PublicKey => Convert.ToBase64String(_private.ExportSubjectPublicKeyInfo());

    internal DeviceChannel Establish(string remoteKey, byte[] transcript)
    {
        if (remoteKey is not { Length: > 0 and <= 256 } || remoteKey == PublicKey) throw new CryptographicException();
        using var remote = ECDiffieHellman.Create();
        var bytes = Convert.FromBase64String(remoteKey);
        remote.ImportSubjectPublicKeyInfo(bytes, out var length);
        if (length != bytes.Length || remote.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
            throw new CryptographicException();
        using var peer = remote.PublicKey;
        var shared = _private.DeriveKeyFromHash(peer, HashAlgorithmName.SHA256);
        try
        {
            return new DeviceChannel(shared, transcript);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    public void Dispose() => _private.Dispose();
}

/// <summary>Separates confirmation and encryption keys and authenticates each frame's routing header.</summary>
internal sealed class DeviceChannel : IDisposable
{
    internal const int MaximumPart = 14 * 1024;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private readonly byte[] _confirmation = new byte[32];
    private readonly AesGcm _cipher;
    private bool _disposed;

    internal DeviceChannel(byte[] shared, byte[] transcript)
    {
        var salt = SHA256.HashData(transcript);
        Span<byte> traffic = stackalloc byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, traffic, salt, "Rokat device traffic"u8);
        HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, _confirmation, salt, "Rokat device confirmation"u8);
        try { _cipher = new AesGcm(traffic, TagLength); }
        finally { CryptographicOperations.ZeroMemory(traffic); }
    }

    internal string Proof(string purpose)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Convert.ToBase64String(HMACSHA256.HashData(_confirmation, Encoding.UTF8.GetBytes(purpose)));
    }

    internal bool VerifyProof(string purpose, string supplied)
    {
        if (supplied is not { Length: 44 }) return false;
        Span<byte> bytes = stackalloc byte[32];
        return Convert.TryFromBase64String(supplied, bytes, out var count) && count == bytes.Length &&
               CryptographicOperations.FixedTimeEquals(bytes, Convert.FromBase64String(Proof(purpose)));
    }

    internal string Seal(ReadOnlySpan<byte> content, string header)
    {
        if (content.Length > MaximumPart) throw new InvalidDataException("Device frame is too large.");
        var buffer = new byte[NonceLength + TagLength + content.Length];
        var nonce = buffer.AsSpan(0, NonceLength);
        RandomNumberGenerator.Fill(nonce);
        _cipher.Encrypt(nonce, content, buffer.AsSpan(NonceLength + TagLength),
            buffer.AsSpan(NonceLength, TagLength), Encoding.UTF8.GetBytes(header));
        return Convert.ToBase64String(buffer);
    }

    internal byte[] Open(string payload, string header)
    {
        if (payload is not { Length: > 0 and <= DeviceSyncLimits.MaxPayloadCharacters })
            throw new InvalidDataException("Invalid device frame length.");
        var buffer = Convert.FromBase64String(payload);
        var length = buffer.Length - NonceLength - TagLength;
        if (length is < 0 or > MaximumPart) throw new InvalidDataException("Invalid device frame length.");
        var plaintext = new byte[length];
        _cipher.Decrypt(buffer.AsSpan(0, NonceLength), buffer.AsSpan(NonceLength + TagLength),
            buffer.AsSpan(NonceLength, TagLength), plaintext, Encoding.UTF8.GetBytes(header));
        return plaintext;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cipher.Dispose();
        CryptographicOperations.ZeroMemory(_confirmation);
    }
}
