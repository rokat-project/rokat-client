using Rokat.Client.Core.Administration;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Converts permission editor choices to masks while preserving permissions outside the editor.</summary>
internal static class ChannelPermissionDraft
{
    public static PermissionRuleMode Mode(ChannelRoleOverwriteDto? overwrite, ChannelPermission permission)
    {
        return overwrite?.Deny.HasFlag(permission) == true ? PermissionRuleMode.Deny :
            overwrite?.Allow.HasFlag(permission) == true ? PermissionRuleMode.Allow : PermissionRuleMode.Inherit;
    }

    public static (ChannelPermission Allow, ChannelPermission Deny) BuildMasks(
        IEnumerable<ChannelPermissionRule> rules, ChannelRoleOverwriteDto? previous)
    {
        var initial = new PermissionOverwriteDraft(previous?.Allow ?? ChannelPermission.None,
            previous?.Deny ?? ChannelPermission.None);
        var draft = rules.Aggregate(initial,
            (current, rule) => current.Choose(rule.Permission, rule.IsAllowed, rule.IsDenied));

        return (draft.Allow, draft.Deny);
    }
}
