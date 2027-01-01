using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Describes a restricted action, or an archived channel when no permission is specified.</summary>
public sealed record ChannelRestrictionItem(ChannelPermission? RestrictedPermission, TextValue Description);
