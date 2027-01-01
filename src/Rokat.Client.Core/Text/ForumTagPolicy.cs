namespace Rokat.Client.Core.Text;

/// <summary>Normalizes forum labels and validates the limits shown by topic and forum editors.</summary>
public static class ForumTagPolicy
{
    public const int MaximumTopicTags = 5;
    public const int MaximumAvailableTags = 20;
    private const int MaximumTagLength = 32;

    public static string Normalize(string value)
    {
        return string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    public static bool IsValid(string value)
    {
        return value.EnumerateRunes().Count() is >= 1 and <= MaximumTagLength &&
               !value.Any(char.IsControl);
    }

    public static bool TryNormalize(IEnumerable<string> values, int maximumCount, out string[] tags)
    {
        tags = [.. values.Select(Normalize).Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
        return tags.Length <= maximumCount && tags.All(IsValid);
    }
}
