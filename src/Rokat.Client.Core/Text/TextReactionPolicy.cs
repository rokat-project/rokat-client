using System.Text;

namespace Rokat.Client.Core.Text;

/// <summary>Defines the reaction and emoji shape accepted by pickers, HTTP responses and live events.</summary>
public static class TextReactionPolicy
{
    public static bool IsValidEmoji(string? emoji)
    {
        if (string.IsNullOrWhiteSpace(emoji) || emoji.Length > 128) return false;

        const string serverPrefix = ":server:";
        const int idLength = 32;
        if (emoji.StartsWith(serverPrefix, StringComparison.Ordinal))
        {
            if (emoji.Length != serverPrefix.Length + idLength + 1 || emoji[^1] != ':') return false;
            foreach (var digit in emoji.AsSpan(serverPrefix.Length, idLength))
                if (digit is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                    return false;
            return true;
        }

        var count = 0;
        foreach (var rune in emoji.AsSpan().EnumerateRunes())
            if (++count > 32 || Rune.IsWhiteSpace(rune) || Rune.IsControl(rune))
                return false;
        return true;
    }

    public static bool IsValidSummary(ReactionSummaryDto? reaction)
    {
        return reaction is not null &&
               IsValidEmoji(reaction.Emoji) &&
               IsValidCount(reaction.Count);
    }

    public static bool IsValidEvent(ReactionEventDto? reaction)
    {
        return reaction is not null &&
               reaction.MessageId != Guid.Empty &&
               reaction.UserId != Guid.Empty &&
               IsValidEmoji(reaction.Emoji) &&
               IsValidCount(reaction.Count);
    }

    private static bool IsValidCount(int count)
    {
        return count is >= 0 and <= 1_000_000;
    }
}
