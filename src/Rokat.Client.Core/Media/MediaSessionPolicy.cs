namespace Rokat.Client.Core.Media;

internal enum MediaSessionDisposition
{
    Continue,
    Rotate,
    Denied,
    Invalid
}

internal readonly record struct MediaGrantIdentity(Guid SessionId, string RoomId, string RoomName);

/// <summary>Decides how a server-confirmed media membership may continue without invoking devices or transport.</summary>
internal static class MediaSessionPolicy
{
    public static MediaSessionDisposition AssessStatus(Guid admittedChannelId, MediaSessionStatusResponse status)
    {
        if (status.ChannelId != admittedChannelId &&
            !(status.ChannelId == Guid.Empty && !status.IsCurrent && status.CanReauthorize))
            return MediaSessionDisposition.Invalid;
        if (status.IsCurrent)
            return status.MovedToChannelId is null ? MediaSessionDisposition.Continue : MediaSessionDisposition.Invalid;
        // A destination recorded before the transfer belongs to the former owner.
        if (status.RevocationReason == "SessionReplaced") return MediaSessionDisposition.Denied;
        return status.CanReauthorize || status.MovedToChannelId is not null
            ? MediaSessionDisposition.Rotate : MediaSessionDisposition.Denied;
    }

    public static bool RequiresReconnect(bool requested, MediaSessionDisposition disposition, bool voiceStarted,
        bool transportDisconnected, MediaGrantIdentity previous, MediaGrantIdentity next)
    {
        return requested || disposition == MediaSessionDisposition.Rotate || !voiceStarted || transportDisconnected ||
               previous != next;
    }

    public static bool RoomChanged(MediaGrantIdentity previous, MediaGrantIdentity next)
    {
        return previous.RoomId != next.RoomId || previous.RoomName != next.RoomName;
    }
}
