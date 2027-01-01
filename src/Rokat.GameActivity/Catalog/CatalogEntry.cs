namespace Rokat.GameActivity.Catalog;

/// <summary>Defines the compact game data shared by the generator and the offline client.</summary>
internal sealed record CatalogEntry(string Id, string Name, string[] ExecutableNames, bool OverlayEnabledByDefault)
{
    public const int MaximumEntries = 65_536;
    public const int MaximumRules = 131_072;
    public const int MaximumBytes = 32 * 1024 * 1024;

    public static bool ValidIdentity(string? id, string? name) =>
        id is { Length: > 0 and <= 32 } && id.All(char.IsAsciiDigit) &&
        !string.IsNullOrWhiteSpace(name) && name.Length <= 128 && !name.Any(char.IsControl);
}
