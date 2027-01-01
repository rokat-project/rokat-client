namespace Rokat.Client.Core.Administration;

/// <summary>Computes advisory role editor availability without granting authority over the server.</summary>
public static class AdministrationEditingPolicy
{
    /// <summary>Checks the role editor prerequisites while allowing stored switches to be displayed read-only.</summary>
    public static bool AreRolePermissionPrerequisitesMet(ChannelPermission permission, ChannelPermission rolePermissions)
    {
        if (permission == ChannelPermission.ActOnAdministration)
            return (rolePermissions & (ChannelPermission.KickMembers | ChannelPermission.RemoveMembers |
                                       ChannelPermission.BanMembers |
                                       ChannelPermission.ModerateMembers)) != 0 ||
                   rolePermissions.HasFlag(ChannelPermission.OpenAdminPanel | ChannelPermission.ManageRoles) ||
                   (rolePermissions.HasFlag(ChannelPermission.ViewChannel) &&
                    (rolePermissions & (ChannelPermission.MuteMembers | ChannelPermission.MoveMembers |
                                        ChannelPermission.ModerateVoice)) != 0);

        return rolePermissions.HasFlag(GetRequiredRolePermission(permission));
    }

    /// <summary>Returns the single prerequisite where the editor requires one specific permission.</summary>
    public static ChannelPermission GetRequiredRolePermission(ChannelPermission permission) => permission switch
    {
            ChannelPermission.ManageRoles or ChannelPermission.ManageServerSettings or
                ChannelPermission.ManageServerAppearance or ChannelPermission.ManageConnectionLinks or
                ChannelPermission.ManageMediaSettings or ChannelPermission.ManageStorageLimits or
                ChannelPermission.ManageDataRetention or ChannelPermission.ViewDiagnostics or
                ChannelPermission.ManageAutoMod or ChannelPermission.RemoveMembers
                or ChannelPermission.ManageIntegrations => ChannelPermission.OpenAdminPanel,
            ChannelPermission.ManageFileStorage => ChannelPermission.UseFileStorage,
            ChannelPermission.ManageMessages or ChannelPermission.UseMarkdown or ChannelPermission.AttachFiles or
                ChannelPermission.AddReactions or ChannelPermission.SendVoiceMessages or
                ChannelPermission.CreatePolls or ChannelPermission.ManagePolls or ChannelPermission.ManagePinnedMessages
                or
                ChannelPermission.StartStreams or ChannelPermission.ModerateVoice or ChannelPermission.MuteMembers or
                ChannelPermission.MoveMembers => ChannelPermission.ViewChannel,
        _ => ChannelPermission.None
    };

    public static bool CanEditRole(Guid roleId, ChannelPermission rolePermissions, bool actorIsCreator,
        ChannelPermission actorPermissions, bool hasAdministrativeMembers)
    {
        return roleId != BuiltInRoleIds.Creator && (actorIsCreator ||
                                                    (!rolePermissions.HasFlag(ChannelPermission.ActOnAdministration) &&
                                                     (actorPermissions.HasFlag(ChannelPermission.ActOnAdministration) ||
                                                      !hasAdministrativeMembers)));
    }

    public static bool CanAssignRole(bool actorIsCreator, ChannelPermission actorPermissions, bool targetIsCreator,
        ChannelPermission targetPermissions, ChannelPermission rolePermissions)
    {
        var canTarget = actorIsCreator || (!targetIsCreator &&
                                           (!targetPermissions.HasFlag(ChannelPermission.OpenAdminPanel) ||
                                            actorPermissions.HasFlag(ChannelPermission.ActOnAdministration)));
        return canTarget && (actorIsCreator || (!rolePermissions.HasFlag(ChannelPermission.ActOnAdministration) &&
                                                (!rolePermissions.HasFlag(ChannelPermission.OpenAdminPanel) ||
                                                 actorPermissions.HasFlag(ChannelPermission.ActOnAdministration))));
    }

    public static bool IsProtectedRole(Guid roleId)
    {
        return roleId == BuiltInRoleIds.Creator || roleId == BuiltInRoleIds.Everyone;
    }
}
