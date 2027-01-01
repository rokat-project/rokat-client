using System.Security.Cryptography;
using System.Text;
using Rokat.Client.Core.Connections;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Binds independent Olm identities to the profile key verified by both participants.</summary>
internal static class DirectDeviceIdentity
{
    internal static string PublicKey(string privateKey)
    {
        using var key = Open(privateKey);
        return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    }

    internal static (string PublicKey, string Signature) Sign(ServerContext context, Guid inboxId,
        DirectMessagePublicIdentity identity)
    {
        using var key = Open(context.ProfileIdentityKey);
        var signature = key.SignData(Transcript(context.InstanceId, context.UserId, context.DeviceId, inboxId, identity),
            HashAlgorithmName.SHA256);
        return (Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), Convert.ToBase64String(signature));
    }

    internal static ECDsa Open(string privateKey)
    {
        var bytes = Convert.FromBase64String(privateKey);
        var key = ECDsa.Create();
        try
        {
            key.ImportPkcs8PrivateKey(bytes, out var length);
            if (length != bytes.Length || key.KeySize != 256) throw new CryptographicException();
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    internal static bool Verify(string publicKey, string signature, byte[] transcript)
    {
        if (publicKey is not { Length: > 0 and <= 256 } || signature is not { Length: > 0 and <= 128 }) return false;
        try
        {
            using var key = ECDsa.Create();
            var publicBytes = Convert.FromBase64String(publicKey);
            key.ImportSubjectPublicKeyInfo(publicBytes, out var length);
            return length == publicBytes.Length && key.KeySize == 256 &&
                   key.ExportParameters(false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value &&
                   key.VerifyData(transcript, Convert.FromBase64String(signature), HashAlgorithmName.SHA256);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or ArgumentException)
        {
            return false;
        }
    }

    internal static bool Verify(Guid instance, Guid user, DirectMessageDeviceDto device) =>
        device is { InboxId: var inbox, DeviceId: var id, Generation: > 0, Identity: { } identity } &&
        inbox != Guid.Empty && id != Guid.Empty &&
        Verify(device.ProfilePublicKey, device.DeviceSignature, Transcript(instance, user, id, inbox, identity));

    internal static bool ValidDirectory(Guid instance, DirectMessagePeerDto directory)
    {
        if (directory.Devices is not { } devices || devices.Any(device => !Verify(instance, directory.UserId, device)))
            return false;
        return devices.Select(device => device.ProfilePublicKey).Distinct(StringComparer.Ordinal).Take(2).Count() <= 1 &&
               devices.DistinctBy(device => device.DeviceId).Count() == devices.Count &&
               devices.DistinctBy(device => device.InboxId).Count() == devices.Count &&
               devices.DistinctBy(device => device.Identity).Count() == devices.Count;
    }

    internal static string Fingerprint(Guid instance, Guid localUser, string localKey, Guid peerUser, string peerKey)
    {
        var (first, second) = localUser.CompareTo(peerUser) < 0
            ? ((localUser, localKey), (peerUser, peerKey)) : ((peerUser, peerKey), (localUser, localKey));
        var text = $"Rokat profile\n{instance:N}\n{first.Item1:N}\n{first.Item2}\n{second.Item1:N}\n{second.Item2}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private static byte[] Transcript(Guid instance, Guid user, Guid deviceId, Guid inboxId,
        DirectMessagePublicIdentity identity) =>
        Encoding.UTF8.GetBytes($"Rokat device\n{instance:N}\n{user:N}\n{deviceId:N}\n{inboxId:N}\n" +
            $"{identity.Curve25519IdentityKey}\n{identity.Ed25519IdentityKey}");
}

/// <summary>Identifies the specific recipient ratchet of a conversation or live negotiation.</summary>
internal sealed record DirectTarget(Guid UserId, string DisplayName, DirectMessageDeviceDto Device)
{
    internal Guid InboxId => Device.InboxId;
    internal long Generation => Device.Generation;
    internal DirectMessagePublicIdentity Identity => Device.Identity;
}
