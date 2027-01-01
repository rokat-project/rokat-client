namespace Rokat.Desktop.Models.Voice;

public enum VoiceMicrophoneState
{
    Unknown,
    Open,
    Muted,
    PushToTalkWaiting,
    Restricted,
    NotPublished,
    Published
}

/// <summary>Maps server microphone states to the shared localized presentation.</summary>
internal static class VoiceMicrophonePresentation
{
    public static string ResourceKey(string? state) => state switch
    {
        "muted" => "VoiceMicState_Muted",
        "active" => "VoiceMicState_Open",
        "unpublished" => "VoiceMicState_NotPublished",
        _ => "VoiceMicState_Unknown"
    };
}
