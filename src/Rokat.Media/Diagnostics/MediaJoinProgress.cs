namespace Rokat.Media.Diagnostics;

public enum MediaJoinStage
{
    Preparation,
    AudioDevices,
    Admission,
    LeavePreviousRoom,
    Transport,
    Audio,
    AudioOutput,
    Microphone,
    Video,
    Presence
}

/// <summary>Tracks the current step of one join across asynchronous media operations without wrapping failures.</summary>
public sealed class MediaJoinProgress
{
    public MediaJoinStage Stage { get; set; }
}
