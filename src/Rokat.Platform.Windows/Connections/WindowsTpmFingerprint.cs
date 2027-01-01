using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Rokat.Platform.Windows.Connections;

/// <summary>Reads the TPM endorsement key fingerprint through the Windows platform cryptography provider.</summary>
internal static partial class WindowsTpmFingerprint
{
    private const string PlatformCryptoProvider = "Microsoft Platform Crypto Provider";
    private const string EndorsementPublicKeyProperty = "PCP_EKPUB";
    private const uint SilentFlag = 0x00000040;
    private const uint X509AsnEncoding = 0x00000001;
    private const uint CngRsaPublicKeyBlob = 72;
    private const uint RsaPublicBlobMagic = 0x31415352;
    private const int RsaPublicBlobHeaderSize = 24;
    private const int MaximumPublicKeyBlobSize = 16 * 1024;
    private const int MaximumEncodedKeySize = 8 * 1024;

    internal static string? TryRead()
    {
        if (!OperatingSystem.IsWindows()) return null;

        nint provider = 0;
        try
        {
            if (NCryptOpenStorageProvider(out provider, PlatformCryptoProvider, 0) != 0) return null;

            if (NCryptGetProperty(provider, EndorsementPublicKeyProperty, null, 0, out var blobSize, SilentFlag) != 0 ||
                blobSize is < RsaPublicBlobHeaderSize or > MaximumPublicKeyBlobSize)
                return null;

            var publicKeyBlob = new byte[blobSize];
            if (NCryptGetProperty(provider, EndorsementPublicKeyProperty, publicKeyBlob, blobSize,
                    out var readSize, SilentFlag) != 0 || readSize != blobSize || !IsRsaPublicKeyBlob(publicKeyBlob))
                return null;

            return HashPublicKey(publicKeyBlob);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException
                                                 or BadImageFormatException or CryptographicException)
        {
            return null;
        }
        finally
        {
            if (provider != 0) _ = NCryptFreeObject(provider);
        }
    }

    private static bool IsRsaPublicKeyBlob(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < RsaPublicBlobHeaderSize || BinaryPrimitives.ReadUInt32LittleEndian(blob) != RsaPublicBlobMagic)
            return false;

        var exponentSize = BinaryPrimitives.ReadUInt32LittleEndian(blob[8..]);
        var modulusSize = BinaryPrimitives.ReadUInt32LittleEndian(blob[12..]);
        var prime1Size = BinaryPrimitives.ReadUInt32LittleEndian(blob[16..]);
        var prime2Size = BinaryPrimitives.ReadUInt32LittleEndian(blob[20..]);
        return exponentSize > 0 && modulusSize > 0 && prime1Size == 0 && prime2Size == 0 &&
               RsaPublicBlobHeaderSize + (long)exponentSize + modulusSize == blob.Length;
    }

    private static string? HashPublicKey(byte[] publicKeyBlob)
    {
        // Windows defines the EK hash over the ASN.1 RSA public key encoding.
        uint encodedSize = 0;
        const nint structureType = (nint)CngRsaPublicKeyBlob;
        if (CryptEncodeObjectEx(X509AsnEncoding, structureType, publicKeyBlob, 0, 0, null, ref encodedSize) == 0 ||
            encodedSize is 0 or > MaximumEncodedKeySize)
            return null;

        var buffer = new byte[encodedSize];
        if (CryptEncodeObjectEx(X509AsnEncoding, structureType, publicKeyBlob, 0, 0, buffer,
                ref encodedSize) == 0 || encodedSize == 0 || encodedSize > buffer.Length)
            return null;

        return Convert.ToHexStringLower(SHA256.HashData(buffer.AsSpan(0, (int)encodedSize)));
    }

    [LibraryImport("ncrypt.dll", EntryPoint = "NCryptOpenStorageProvider", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NCryptOpenStorageProvider(out nint provider, string providerName, uint flags);

    [LibraryImport("ncrypt.dll", EntryPoint = "NCryptGetProperty", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NCryptGetProperty(nint handle, string propertyName, [Out] byte[]? output, uint outputSize,
        out uint resultSize, uint flags);

    [LibraryImport("ncrypt.dll", EntryPoint = "NCryptFreeObject")]
    private static partial int NCryptFreeObject(nint handle);

    [LibraryImport("crypt32.dll", EntryPoint = "CryptEncodeObjectEx")]
    private static partial int CryptEncodeObjectEx(uint encodingType, nint structureType, [In] byte[] structureInfo,
        uint flags, nint encodeParameters, [Out] byte[]? encoded, ref uint encodedSize);
}
