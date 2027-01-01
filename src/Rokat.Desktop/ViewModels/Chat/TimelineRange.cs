using System.Diagnostics.CodeAnalysis;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Checks whether existing rows can be preserved when a timeline grows at either end.</summary>
internal static class TimelineRange
{
    public static bool Matches([NotNullWhen(true)] IReadOnlyList<MessageDto>? previous,
        IReadOnlyList<MessageDto> incoming,
        IReadOnlyList<ChatMessageItem> rows, bool prepend)
    {
        if (previous is null || previous.Count == 0 || incoming.Count <= previous.Count ||
            (prepend ? rows.Count < previous.Count : rows.Count != previous.Count)) return false;
        var offset = prepend ? incoming.Count - previous.Count : 0;
        for (var index = 0; index < previous.Count; index++)
        {
            var old = previous[index];
            var row = rows[index].Message;
            if ((row.AuthorId, row.ClientMessageId) != (old.AuthorId, old.ClientMessageId) ||
                !Equals(incoming[index + offset], old)) return false;
        }
        return true;
    }
}
