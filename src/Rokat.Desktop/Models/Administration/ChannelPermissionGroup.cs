using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Groups channel permission rules under a localized heading in their catalog order.</summary>
public sealed class ChannelPermissionGroup(TextValue name, IReadOnlyList<ChannelPermissionRule> rules)
{
    public TextValue Name { get; } = name;
    public IReadOnlyList<ChannelPermissionRule> Rules { get; } = rules;
}
