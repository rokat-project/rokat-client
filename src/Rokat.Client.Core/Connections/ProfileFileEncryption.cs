using System.Security.Cryptography;
using System.Text;

namespace Rokat.Client.Core.Connections;

/// <summary>Authenticates each stored profile file with its profile key and relative path.</summary>
public static class ProfileFileEncryption
{
    private static ReadOnlySpan<byte> Magic => "ROKATPF1"u8;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = 8 + NonceSize + TagSize;

    public static bool IsEncrypted(ReadOnlySpan<byte> bytes) => bytes.StartsWith(Magic);

    public static byte[] Encrypt(ReadOnlySpan<byte> data, ReadOnlySpan<byte> key, string relativePath)
    {
        var result = new byte[checked(HeaderSize + data.Length)];
        Magic.CopyTo(result);
        var nonce = result.AsSpan(Magic.Length, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var cipher = new AesGcm(key, TagSize);
        cipher.Encrypt(nonce, data, result.AsSpan(HeaderSize), result.AsSpan(Magic.Length + NonceSize, TagSize),
            PathBinding(relativePath));
        return result;
    }

    public static byte[] Decrypt(ReadOnlySpan<byte> data, ReadOnlySpan<byte> key, string relativePath)
    {
        if (data.Length < HeaderSize || !IsEncrypted(data))
            throw new InvalidDataException("The protected profile file has an invalid format.");

        var result = new byte[data.Length - HeaderSize];
        try
        {
            using var cipher = new AesGcm(key, TagSize);
            cipher.Decrypt(data.Slice(Magic.Length, NonceSize), data[HeaderSize..],
                data.Slice(Magic.Length + NonceSize, TagSize), result, PathBinding(relativePath));
            return result;
        }
        catch (CryptographicException error)
        {
            CryptographicOperations.ZeroMemory(result);
            throw new InvalidDataException("The protected profile file could not be authenticated.", error);
        }
    }

    private static byte[] PathBinding(string relativePath) =>
        Encoding.UTF8.GetBytes(relativePath.Replace('\\', '/').ToUpperInvariant());
}
