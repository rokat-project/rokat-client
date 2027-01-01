namespace Rokat.Client.Core.Media;

/// <summary>Plans voice moderation requests from the menu snapshot and the latest room state.</summary>
public static class VoiceAdminModerationPolicy
{
    private const string Microphone = "microphone";
    private static readonly IReadOnlyList<string> MicrophoneSources = Array.AsReadOnly<string>([Microphone]);
    private static readonly IReadOnlyList<string> CameraSources = Array.AsReadOnly<string>(["camera"]);

    private static readonly IReadOnlyList<string> ScreenSources =
        Array.AsReadOnly<string>(["screen_share", "screen_share_audio"]);

    /// <summary>Checks whether the current permission set allows the requested menu action.</summary>
    public static bool CanApply(AdminUserVoiceAction action,
        IReadOnlyList<VoiceRestrictionResponse> menuRestrictions, ChannelPermission permissions)
    {
        return action switch
        {
            AdminUserVoiceAction.BlockMicrophone => CanToggle(MicrophoneSources, menuRestrictions,
                permissions.HasFlag(ChannelPermission.MuteMembers), permissions),
            AdminUserVoiceAction.BlockCamera => CanToggle(CameraSources, menuRestrictions,
                permissions.HasFlag(ChannelPermission.ModerateVoice), permissions),
            AdminUserVoiceAction.BlockScreen => CanToggle(ScreenSources, menuRestrictions,
                permissions.HasFlag(ChannelPermission.ModerateVoice), permissions),
            AdminUserVoiceAction.AllowEntry => CanAllowEntry(
                menuRestrictions.Where(restriction => restriction.DenyJoin).ToArray(), permissions),
            _ => permissions.HasFlag(ChannelPermission.ModerateVoice)
        };
    }

    /// <summary>Checks whether every publish source targeted by a block action is already restricted.</summary>
    public static bool IsPublishingBlocked(AdminUserVoiceAction action,
        IReadOnlyList<VoiceRestrictionResponse> restrictions) =>
        IsActionBlocked(action, restrictions);

    /// <summary>Creates requests that still match the participant and restriction snapshots shown to the operator.</summary>
    public static IReadOnlyList<ModerateVoiceRequest> CreateRequests(AdminUserVoiceAction action,
        Guid channelId, Guid userId, IReadOnlyList<VoiceParticipantResponse> menuConnections,
        IReadOnlyList<VoiceRestrictionResponse> menuRestrictions, VoiceChannelStateResponse currentState,
        ChannelPermission permissions)
    {
        // A reopened connection must not be disconnected by an old context-menu click.
        if (action == AdminUserVoiceAction.Disconnect)
            return (ModerateVoiceRequest[])[.. currentState.Participants.Where(connection => connection.UserId == userId &&
                                                                 menuConnections.Any(previous =>
                                                                     previous.SessionId == connection.SessionId))
                .Select(connection => new ModerateVoiceRequest(Guid.NewGuid(), channelId, userId,
                    VoiceModerationAction.Exclude, TargetAdmissionId: connection.SessionId))];

        var menuUserRestrictions = menuRestrictions.Where(restriction => restriction.UserId == userId).ToArray();
        var restrictions = currentState.Restrictions.Where(restriction => restriction.UserId == userId).ToArray();
        if (action == AdminUserVoiceAction.AllowEntry)
        {
            var menuEntryRestrictions = menuUserRestrictions.Where(restriction => restriction.DenyJoin).ToArray();
            var currentEntryRestrictions = restrictions.Where(restriction => restriction.DenyJoin).ToArray();
            if (!RestrictionSetsMatch(menuEntryRestrictions, currentEntryRestrictions) ||
                !CanAllowEntry(currentEntryRestrictions, permissions)) return [];

            return (ModerateVoiceRequest[])[.. currentEntryRestrictions.Select(restriction =>
                new ModerateVoiceRequest(Guid.NewGuid(), channelId, userId,
                    VoiceModerationAction.LiftRestriction, RestrictionId: restriction.Id,
                    ExpectedVersion: restriction.Version))];
        }

        var sources = PublishSources(action);
        var menuSourceRestrictions = menuUserRestrictions.Where(restriction => !restriction.DenyJoin &&
            restriction.DeniedPublishSources.Any(sources.Contains)).ToArray();
        var currentSourceRestrictions = restrictions.Where(restriction => !restriction.DenyJoin &&
            restriction.DeniedPublishSources.Any(sources.Contains)).ToArray();
        if (!RestrictionSetsMatch(menuSourceRestrictions, currentSourceRestrictions)) return [];

        if (IsActionBlocked(action, menuUserRestrictions))
        {
            if (currentSourceRestrictions.Any(restriction => !CanLift(restriction, permissions))) return [];
            return (ModerateVoiceRequest[])[.. currentSourceRestrictions
                .Select(restriction => CreateAllowRequest(action, channelId, userId, restriction, sources,
                    permissions)!)];
        }

        var missingSources = sources.Where(source => !IsSourceBlocked(source, restrictions)).ToArray();
        return missingSources.Length == 0
            ? []
            :
            [
                new ModerateVoiceRequest(Guid.NewGuid(), channelId, userId,
                    VoiceModerationAction.RestrictPublishing, PublishSources: missingSources,
                    RestrictionId: Guid.NewGuid(), ExpectedVersion: 0)
            ];
    }

    private static ModerateVoiceRequest? CreateAllowRequest(AdminUserVoiceAction action, Guid channelId, Guid userId,
        VoiceRestrictionResponse restriction, IReadOnlyList<string> sources, ChannelPermission permissions)
    {
        var remainingSources = restriction.DeniedPublishSources.Where(source => !sources.Contains(source)).ToArray();
        if (remainingSources.Length == restriction.DeniedPublishSources.Count)
            return null;

        if (remainingSources.Length == 0)
        {
            return CanLift(restriction, permissions)
                ? new ModerateVoiceRequest(Guid.NewGuid(), channelId, userId, VoiceModerationAction.LiftRestriction,
                    RestrictionId: restriction.Id, ExpectedVersion: restriction.Version)
                : null;
        }

        return CanUpdateRestriction(restriction, action, permissions)
            ? new ModerateVoiceRequest(Guid.NewGuid(), channelId, userId, VoiceModerationAction.RestrictPublishing,
                ExpiresAt: restriction.ExpiresAt, PublishSources: remainingSources, Reason: restriction.Reason,
                RestrictionId: restriction.Id, ExpectedVersion: restriction.Version)
            : null;
    }

    private static bool CanUpdateRestriction(VoiceRestrictionResponse restriction, AdminUserVoiceAction action,
        ChannelPermission permissions) =>
        action switch
        {
            AdminUserVoiceAction.BlockMicrophone => permissions.HasFlag(ChannelPermission.MuteMembers),
            _ => permissions.HasFlag(ChannelPermission.ModerateVoice)
        } && (!restriction.DeniedPublishSources.Contains(Microphone) ||
               permissions.HasFlag(ChannelPermission.MuteMembers)) &&
        (restriction.DeniedPublishSources.All(source => source == Microphone) ||
         permissions.HasFlag(ChannelPermission.ModerateVoice));

    private static bool IsSourceBlocked(string source, IReadOnlyList<VoiceRestrictionResponse> restrictions) =>
        restrictions.Any(restriction => !restriction.DenyJoin &&
                                        restriction.DeniedPublishSources.Contains(source));

    private static bool RestrictionSetsMatch(VoiceRestrictionResponse[] menuRestrictions,
        VoiceRestrictionResponse[] currentRestrictions) =>
        menuRestrictions.Length == currentRestrictions.Length && menuRestrictions.All(previous =>
            currentRestrictions.Any(current => current.Id == previous.Id && current.Version == previous.Version));

    private static bool CanLift(VoiceRestrictionResponse restriction, ChannelPermission permissions) =>
        (!restriction.DeniedPublishSources.Contains(Microphone) ||
         permissions.HasFlag(ChannelPermission.MuteMembers)) &&
        ((!restriction.DenyJoin && restriction.DeniedPublishSources.All(source => source == Microphone)) ||
         permissions.HasFlag(ChannelPermission.ModerateVoice));

    private static bool IsPublishingBlocked(IReadOnlyList<string> sources,
        IReadOnlyList<VoiceRestrictionResponse> restrictions) =>
        sources.All(source => IsSourceBlocked(source, restrictions));

    private static bool IsActionBlocked(AdminUserVoiceAction action,
        IReadOnlyList<VoiceRestrictionResponse> restrictions)
    {
        var sources = PublishSources(action);
        return action == AdminUserVoiceAction.BlockScreen
            ? sources.Any(source => IsSourceBlocked(source, restrictions))
            : IsPublishingBlocked(sources, restrictions);
    }

    private static bool CanToggle(IReadOnlyList<string> sources,
        IReadOnlyList<VoiceRestrictionResponse> restrictions, bool canRestrict, ChannelPermission permissions)
    {
        var blocked = sources.Count > 1
            ? sources.Any(source => IsSourceBlocked(source, restrictions))
            : IsPublishingBlocked(sources, restrictions);
        if (!blocked) return canRestrict;
        return restrictions.Where(restriction => !restriction.DenyJoin &&
                restriction.DeniedPublishSources.Any(sources.Contains))
            .All(restriction => CanLift(restriction, permissions));
    }

    private static bool CanAllowEntry(VoiceRestrictionResponse[] entryRestrictions,
        ChannelPermission permissions) =>
        permissions.HasFlag(ChannelPermission.ModerateVoice) && entryRestrictions.Length > 0 &&
        entryRestrictions.All(restriction => restriction.DeniedPublishSources.Count == 0);

    private static IReadOnlyList<string> PublishSources(AdminUserVoiceAction action) => action switch
    {
        AdminUserVoiceAction.BlockMicrophone => MicrophoneSources,
        AdminUserVoiceAction.BlockCamera => CameraSources,
        AdminUserVoiceAction.BlockScreen => ScreenSources,
        AdminUserVoiceAction.Disconnect or AdminUserVoiceAction.AllowEntry => throw new ArgumentOutOfRangeException(nameof(action)),
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };
}
