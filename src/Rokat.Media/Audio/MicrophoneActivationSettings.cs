namespace Rokat.Media.Audio;

/// <summary>Configures energy-based pause attenuation and optional speech-only microphone activation.</summary>
public sealed record MicrophoneActivationSettings(
    bool Enabled = true,
    bool SpeechActivationEnabled = false,
    float SpeechThreshold = 0.5f)
{
    public void Validate()
    {
        if (!float.IsFinite(SpeechThreshold) || SpeechThreshold is < 0.05f or > 0.95f)
            throw new ArgumentOutOfRangeException(nameof(SpeechThreshold),
                "Speech threshold must be finite and between 0.05 and 0.95.");
    }
}
