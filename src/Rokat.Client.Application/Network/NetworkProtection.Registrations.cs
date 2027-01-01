using System.Security.Cryptography;
using System.Text;

namespace Rokat.Client.Application.Network;

public static partial class NetworkProtection
{
    private const int SignatureBytes = 64;
    internal const int RegistrationBytes = 64 + SignatureBytes;

    /// <summary>Binds the local ECDH public point to a registration independently of the storage server.</summary>
    public static byte[] RegisterDevice(ReadOnlySpan<byte> spki, Guid instance, Guid user, Guid deviceId,
        string profileIdentityKey)
    {
        if (instance == Guid.Empty || user == Guid.Empty || deviceId == Guid.Empty || spki.Length != SpkiBytes)
            throw new CryptographicException();
        using var ecdh = ECDiffieHellman.Create();
        ecdh.ImportSubjectPublicKeyInfo(spki, out var length);
        var parameters = ecdh.ExportParameters(false);
        if (length != spki.Length || parameters.Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value ||
            parameters.Q.X is not { Length: 32 } x || parameters.Q.Y is not { Length: 32 } y)
            throw new CryptographicException();
        byte[] point = [.. x, .. y];
        var signature = Sign(profileIdentityKey, $"register/{instance:N}/{user:N}/{deviceId:N}/", point);
        return [.. point, .. signature];
    }

    internal static byte[] VerifyRegistration(Guid instance, Guid user, NetworkDeviceKeyDto device,
        string profileIdentityKey)
    {
        if (device.DeviceId == Guid.Empty || device.PublicKey is not { Length: RegistrationBytes })
            throw new CryptographicException();
        var point = device.PublicKey.AsSpan(0, 64);
        Verify(profileIdentityKey, $"register/{instance:N}/{user:N}/{device.DeviceId:N}/", point,
            device.PublicKey.AsSpan(64));
        using var remote = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = [.. point[..32]], Y = [.. point[32..]] }
        });
        return remote.ExportSubjectPublicKeyInfo();
    }

    private static byte[] Sign(string identityKey, string label, ReadOnlySpan<byte> data)
    {
        using var signer = LoadIdentity(identityKey);
        byte[] message = [.. Encoding.UTF8.GetBytes(Domain + label), .. data];
        return signer.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    private static void Verify(string identityKey, string label, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        using var identity = LoadIdentity(identityKey);
        byte[] message = [.. Encoding.UTF8.GetBytes(Domain + label), .. data];
        if (!identity.VerifyData(message, signature, HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            throw new CryptographicException("Unverified Network device binding.");
    }

    private static ECDsa LoadIdentity(string identityKey)
    {
        var bytes = Convert.FromBase64String(identityKey);
        var identity = ECDsa.Create();
        try
        {
            identity.ImportPkcs8PrivateKey(bytes, out var consumed);
            if (consumed != bytes.Length ||
                identity.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
                throw new CryptographicException();
            return identity;
        }
        catch
        {
            identity.Dispose();
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
