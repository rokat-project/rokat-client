namespace Rokat.Client.Core.Localization;

/// <summary>Normalizes the supported application languages; English is the default.</summary>
public static class ClientLanguage
{
    public const string Default = "en";
    private static readonly HashSet<string> Supported = new(StringComparer.OrdinalIgnoreCase) { Default, "ru" };

    public static string Normalize(string? locale) => TryNormalize(locale) ?? Default;

    /// <summary>Returns the supported base language of an explicit locale, or null.</summary>
    public static string? TryNormalize(string? locale)
    {
        if (string.IsNullOrWhiteSpace(locale)) return null;
        var value = locale.Trim();
        var separator = value.IndexOf('-');
        var language = separator < 0 ? value : value[..separator];
        return Supported.Contains(language) ? language.ToLowerInvariant() : null;
    }
}
