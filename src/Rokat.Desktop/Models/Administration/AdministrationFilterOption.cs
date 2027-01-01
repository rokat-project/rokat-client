using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Describes a localized filter choice, with an optional label for unknown server actions.</summary>
public sealed record AdministrationFilterOption(string Id, string NameKey, string? FallbackKey = null)
{
    public TextValue Name => FallbackKey is null ? TextValue.Resource(NameKey) : TextValue.Resource(NameKey).Or(FallbackKey);
}
