namespace Rokat.Client.Core.Administration;

public sealed record ModerationDraft(
    string Action,
    bool PermanentBan,
    decimal? BanMinutes,
    string Reason,
    Guid? AdmissionId = null,
    Guid? ChannelId = null,
    Guid? DestinationChannelId = null,
    bool MicrophoneRestricted = false);

public sealed record PreparedModerationCommand(Guid RequestId, ModerationDraft Draft, DateTimeOffset? BanExpiresAt);

/// <summary>Validates the client-side shape of moderation actions against the server's latest advertised capabilities.</summary>
public static class ModerationPolicy
{
    private static bool IsBanMinutesValid(decimal? minutes)
    {
        return minutes is > 0 and <= 525600 && decimal.Truncate(minutes.Value) == minutes.Value;
    }

    public static bool IsBanDraftValid(bool permanent, decimal? minutes, string reason)
    {
        return reason.Length <= 512 && (permanent || IsBanMinutesValid(minutes));
    }

    public static bool CanRequest(string action, ChannelPermission permissions, bool permanent, decimal? minutes,
        string reason, bool canMute, bool canMove, bool hasDestination)
    {
        return action switch
        {
            "kick" => permissions.HasFlag(ChannelPermission.KickMembers),
            "ban" => permissions.HasFlag(ChannelPermission.BanMembers) && IsBanDraftValid(permanent, minutes, reason),
            "mute" => canMute,
            "move" => canMove && hasDestination,
            _ => false
        };
    }
}

/// <summary>Retains one request identity, immutable payload and historical ban expiry until the action is acknowledged.</summary>
public sealed class ModerationCommandAttempt
{
    private PreparedModerationCommand? _pending;

    public PreparedModerationCommand Prepare(ModerationDraft draft, DateTimeOffset now)
    {
        if (draft.Action is not ("kick" or "ban" or "mute" or "move") ||
            (draft.Action == "ban" &&
             !ModerationPolicy.IsBanDraftValid(draft.PermanentBan, draft.BanMinutes, draft.Reason)) ||
            (draft.Action is "mute" or "move" && (draft.AdmissionId is null || draft.AdmissionId == Guid.Empty ||
                                                  draft.ChannelId is null || draft.ChannelId == Guid.Empty)) ||
            (draft.Action == "move" && (draft.DestinationChannelId is null ||
                                        draft.DestinationChannelId == Guid.Empty ||
                                        draft.DestinationChannelId == draft.ChannelId)))
            throw new ArgumentException("The moderation draft is invalid.", nameof(draft));
        if (_pending is { } pending && pending.Draft == draft) return pending;
        DateTimeOffset? expiry = draft is { Action: "ban", PermanentBan: false }
            ? now.ToUniversalTime().AddMinutes((double)draft.BanMinutes!.Value)
            : null;
        return _pending = new PreparedModerationCommand(Guid.NewGuid(), draft, expiry);
    }

    public void Confirm(PreparedModerationCommand command)
    {
        if (_pending?.RequestId == command.RequestId) _pending = null;
    }
}
