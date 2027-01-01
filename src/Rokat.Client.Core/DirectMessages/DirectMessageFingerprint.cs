using System.Security.Cryptography;
using System.Text;

namespace Rokat.Client.Core.DirectMessages;

/// <summary>Produces the shared Olm identity fingerprint that both participants compare to verify their conversation.</summary>
public static class DirectMessageFingerprint
{
    private static readonly string[] EmojiAlphabet =
    [
        "🍎", "🍐", "🍊", "🍋", "🍌", "🍉", "🍇", "🍓", "🍒", "🍑", "🍍", "🥝", "🥕", "🌽", "🥑", "🍄",
        "🐶", "🐱", "🐭", "🐰", "🦊", "🐻", "🐼", "🐨", "🐯", "🦁", "🐮", "🐷", "🐸", "🐵", "🐔", "🐧",
        "🌞", "🌙", "⭐", "☁️", "⛄", "🌈", "🌊", "🔥", "🌵", "🌴", "🌲", "🌷", "🌻", "🍁", "🍀", "🍂",
        "⚽", "🏀", "🎾", "🎯", "🎲", "🎸", "🎺", "🎹", "📚", "🔑", "🔔", "🎁", "🧲", "💡", "⌚", "🚀"
    ];

    public static string Create(Guid instanceId, Guid profileId, Guid peerId, DirectMessagePublicIdentity local,
        DirectMessagePublicIdentity peer)
    {
        var (firstId, secondId, first, second) = profileId.CompareTo(peerId) < 0
            ? (profileId, peerId, local, peer) : (peerId, profileId, peer, local);
        var transcript = $"Rokat Olm identity v1\n{instanceId:N}\n{firstId:N}\n" +
                         $"{first.Curve25519IdentityKey}\n{first.Ed25519IdentityKey}\n{secondId:N}\n" +
                         $"{second.Curve25519IdentityKey}\n{second.Ed25519IdentityKey}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(transcript)));
    }

    public static string ToEmoji(string fingerprint)
    {
        // Twenty-two six-bit symbols cover 132 bits of the digest. Both clients use this fixed alphabet.
        var bytes = Convert.FromHexString(fingerprint);
        var symbols = new string[22];
        for (var index = 0; index < symbols.Length; index++)
        {
            var bit = index * 6;
            var window = (bytes[bit / 8] << 8) | bytes[bit / 8 + 1];
            symbols[index] = EmojiAlphabet[(window >> (10 - bit % 8)) & 63];
        }

        return string.Join(' ', symbols);
    }
}
