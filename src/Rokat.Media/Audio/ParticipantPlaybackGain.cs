namespace Rokat.Media.Audio;

/// <summary>Local playback gain for another participant's microphone, independent of output and screen audio.</summary>
public static class ParticipantPlaybackGain
{
    public const float Maximum = 3f;
    public const int MaximumPercent = (int)(Maximum * 100);

    public static bool IsValid(float gain) => float.IsFinite(gain) && gain is >= 0 and <= Maximum;
}
