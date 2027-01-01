namespace Rokat.Desktop.Models.Chat;

/// <summary>Identifies an exact source range which can open a single server profile.</summary>
public readonly record struct ProfileMention(int Offset, string Text, Guid UserId)
{
    /// <summary>Reads only the server snapshot for this version, without looking up names in the live directory.</summary>
    internal static IReadOnlyList<ProfileMention> From(MessageDto message)
    {
        if (message is not
            {
                IsDeleted: false, Kind: MessageKind.Text, Content: { } content,
                ProfileMentions: { Count: > 0 } ranges
            }) return [];
        var mentions = new List<ProfileMention>();
        var end = 0;
        foreach (var range in ranges)
        {
            if (range is null || range.ProfileId == Guid.Empty || range.Offset < end || range.Length < 2 ||
                range.Offset > content.Length - range.Length || content[range.Offset] != '@') return [];
            mentions.Add(new ProfileMention(range.Offset, content.Substring(range.Offset, range.Length), range.ProfileId));
            end = range.Offset + range.Length;
        }

        return mentions;
    }
}
