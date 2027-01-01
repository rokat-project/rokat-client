using System.Security.Cryptography;
using System.Text;

namespace Rokat.Client.Application.Network;

/// <summary>Separates discovery, read authorization, per-instance encryption and registered-device key delivery.</summary>
public static partial class NetworkProtection
{
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int SpkiBytes = 91;
    private const int Overhead = 4 + NonceBytes + TagBytes;
    private const string Domain = "Rokat.Network.v1/";
    public const int MaximumPayload = 32 * 1024 * 1024;

    internal static byte[] Derive(ReadOnlySpan<byte> key, string label)
    {
        return key.Length != 32
            ? throw new CryptographicException("Invalid Network key.")
            : HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(Domain + label));
    }

    public static NetworkRecoverRequest Access(ReadOnlySpan<byte> root, Guid instanceId) =>
        new(Derive(root, $"locator/{instanceId:N}"), Derive(root, $"proof/{instanceId:N}"));

    public static byte[] SealCopy(ReadOnlySpan<byte> root, Guid instanceId, Guid userId,
        Guid generation, ReadOnlySpan<byte> contents)
    {
        if (contents.Length is 0 or > MaximumPayload - Overhead)
            throw new InvalidDataException("Profile payload exceeds the Network format limit.");
        var key = Derive(root, $"payload/{instanceId:N}");
        try { return Seal("RNP1"u8, key, contents, $"copy/{instanceId:N}/{userId:N}/{generation:N}"); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public static byte[] OpenCopy(ReadOnlySpan<byte> root, Guid expectedInstanceId, NetworkProfileDto profile)
    {
        if (expectedInstanceId == Guid.Empty || expectedInstanceId != profile.InstanceId ||
            profile.UserId == Guid.Empty || profile.Generation == Guid.Empty ||
            profile.Payload is not { Length: > Overhead and <= MaximumPayload })
            throw new InvalidDataException("Unexpected Network profile binding.");
        var key = Derive(root, $"payload/{expectedInstanceId:N}");
        try
        {
            return Open("RNP1"u8, key, profile.Payload,
                $"copy/{expectedInstanceId:N}/{profile.UserId:N}/{profile.Generation:N}");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public static byte[] CreateDeviceKey()
    {
        using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return key.ExportPkcs8PrivateKey();
    }

    public static byte[] DevicePublicKey(ReadOnlySpan<byte> privateKey)
    {
        using var device = ECDiffieHellman.Create();
        device.ImportPkcs8PrivateKey(privateKey, out var length);
        if (length != privateKey.Length || device.KeySize != 256) throw new CryptographicException();
        return device.ExportSubjectPublicKeyInfo();
    }

    public static NetworkKeyWrapDto WrapDevice(ReadOnlySpan<byte> root, Guid instance, Guid user,
        Guid generation, NetworkDeviceKeyDto device, string profileIdentityKey)
    {
        if (root.Length != 32 || device.DeviceId == Guid.Empty) throw new CryptographicException();
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var label = $"device/{instance:N}/{user:N}/{generation:N}/{device.DeviceId:N}";
        var recipient = VerifyRegistration(instance, user, device, profileIdentityKey);
        var key = Exchange(ephemeral, recipient, label);
        try
        {
            var wrap = Seal("RNK1"u8, key, root, label);
            byte[] envelope = [.. ephemeral.ExportSubjectPublicKeyInfo(), .. wrap];
            var signature = Sign(profileIdentityKey,
                $"wrap/{instance:N}/{user:N}/{generation:N}/{device.DeviceId:N}/", envelope);
            return new NetworkKeyWrapDto(device.DeviceId, [.. envelope, .. signature]);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public static byte[] UnwrapDevice(ReadOnlySpan<byte> privateKey, Guid instance, Guid user,
        Guid generation, Guid deviceId, ReadOnlySpan<byte> envelope, string profileIdentityKey)
    {
        if (envelope.Length != SpkiBytes + Overhead + 32 + SignatureBytes) throw new CryptographicException();
        Verify(profileIdentityKey, $"wrap/{instance:N}/{user:N}/{generation:N}/{deviceId:N}/",
            envelope[..^SignatureBytes], envelope[^SignatureBytes..]);
        using var device = ECDiffieHellman.Create();
        device.ImportPkcs8PrivateKey(privateKey, out var length);
        if (length != privateKey.Length || device.KeySize != 256) throw new CryptographicException();
        var label = $"device/{instance:N}/{user:N}/{generation:N}/{deviceId:N}";
        var key = Exchange(device, envelope[..SpkiBytes], label);
        try { return Open("RNK1"u8, key, envelope[SpkiBytes..^SignatureBytes], label); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static byte[] Exchange(ECDiffieHellman own, ReadOnlySpan<byte> remote, string label)
    {
        if (remote.Length != SpkiBytes) throw new CryptographicException();
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(remote, out var consumed);
        if (consumed != remote.Length ||
            peer.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
            throw new CryptographicException();
        var shared = own.DeriveKeyFromHash(peer.PublicKey, HashAlgorithmName.SHA256);
        try { return Derive(shared, label); }
        finally { CryptographicOperations.ZeroMemory(shared); }
    }

    private static byte[] Seal(ReadOnlySpan<byte> magic, ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> plaintext, string label)
    {
        var result = new byte[Overhead + plaintext.Length];
        magic.CopyTo(result);
        var nonce = result.AsSpan(4, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var cipher = new AesGcm(key, TagBytes);
        cipher.Encrypt(nonce, plaintext, result.AsSpan(4 + NonceBytes, plaintext.Length),
            result.AsSpan(result.Length - TagBytes), Encoding.UTF8.GetBytes(Domain + label));
        return result;
    }

    private static byte[] Open(ReadOnlySpan<byte> magic, ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> payload, string label)
    {
        if (payload.Length <= Overhead || !payload.StartsWith(magic))
            throw new InvalidDataException("Unknown protected Network format.");
        var result = new byte[payload.Length - Overhead];
        using var cipher = new AesGcm(key, TagBytes);
        cipher.Decrypt(payload.Slice(4, NonceBytes), payload.Slice(4 + NonceBytes, result.Length),
            payload[^TagBytes..], result, Encoding.UTF8.GetBytes(Domain + label));
        return result;
    }
}
