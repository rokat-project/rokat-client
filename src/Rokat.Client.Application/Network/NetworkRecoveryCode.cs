using System.Security.Cryptography;

namespace Rokat.Client.Application.Network;

/// <summary>Encodes 256 random bits and a checksum as a paste-friendly recovery code.</summary>
public static class NetworkRecoveryCode
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
    public static string Generate() => Format(RandomNumberGenerator.GetBytes(32));

    public static string Format(ReadOnlySpan<byte> secret)
    {
        if (secret.Length != 32) throw new ArgumentException("Expected 32 bytes.", nameof(secret));
        Span<byte> data = stackalloc byte[35];
        secret.CopyTo(data);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(secret, hash);
        hash[..3].CopyTo(data[32..]);
        Span<char> result = stackalloc char[67];
        "RN1".CopyTo(result);
        var index = 3;
        var bits = 0;
        var buffer = 0;
        var count = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                if (count++ % 7 == 0) result[index++] = '-';
                result[index++] = Alphabet[(buffer >> bits) & 31];
            }
        }
        CryptographicOperations.ZeroMemory(data);
        return new string(result[..index]);
    }

    public static byte[] DeriveSyncKey(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        Span<byte> decoded = stackalloc byte[35];
        Span<char> symbols = stackalloc char[59];
        var length = 0;
        if (code.Length > 128) throw new FormatException("Invalid recovery code.");
        foreach (var c in code.AsSpan())
        {
            if (c == '-' || char.IsWhiteSpace(c)) continue;
            if (length == symbols.Length || !char.IsAscii(c)) throw new FormatException("Invalid recovery code.");
            symbols[length++] = char.ToUpperInvariant(c);
        }
        if (length != symbols.Length || symbols[..3] is not "RN1")
            throw new FormatException("Invalid recovery code.");
        var bits = 0;
        var buffer = 0;
        var index = 0;
        try
        {
            foreach (var symbol in symbols[3..])
            {
                var value = Alphabet.IndexOf(symbol);
                if (value < 0) throw new FormatException("Invalid recovery code.");
                buffer = (buffer << 5) | value;
                bits += 5;
                if (bits < 8) continue;
                bits -= 8;
                decoded[index++] = (byte)(buffer >> bits);
            }
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(decoded[..32], hash);
            return !CryptographicOperations.FixedTimeEquals(decoded[32..], hash[..3])
                ? throw new FormatException("Invalid recovery code.")
                : NetworkProtection.Derive(decoded[..32], "root");
        }
        finally
        {
            symbols.Clear();
            CryptographicOperations.ZeroMemory(decoded);
        }
    }
}
