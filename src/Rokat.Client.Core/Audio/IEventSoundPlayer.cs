namespace Rokat.Client.Core.Audio;

public enum AppSound
{
    VoiceJoin,
    VoiceLeave,
    Message,
    ParticipantJoin,
    ParticipantLeave,
    MicOff,
    MicOn,
    DeafenOn,
    DeafenOff,
    Mention,
    StreamStart,
    StreamStop,
    ConnectionLost,
    ConnectionRestored,
    PttActivate,
    PttDeactivate,
    UserMoved,
    IncomingRing,
    OutgoingRing,
    ViewerJoin,
    ViewerLeave,
    Moderation
}

/// <summary>Plays local action confirmations and independently suppressible application notifications.</summary>
public interface IEventSoundPlayer
{
    Task PlayAsync(AppSound sound, CancellationToken cancellationToken = default);

    Task PlayNotificationAsync(AppSound sound, CancellationToken cancellationToken = default);

    void SetDoNotDisturb(bool enabled)
    {
    }
}
