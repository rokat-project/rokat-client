namespace Rokat.Media.Audio;

public enum VoiceNoiseSuppressionLevel
{
    Low,
    Moderate,
    High,
    VeryHigh
}

/// <summary>Defines the user-adjustable APM settings supported by the fixed 48 kHz mono microphone path.</summary>
public sealed record WebRtcProcessingSettings
{
    public static WebRtcProcessingSettings Default { get; } = new();
    public bool EchoCancellationEnabled { get; init; }
    public int EchoDelayMilliseconds { get; init; } = 40;
    public bool NoiseSuppressionEnabled { get; init; } = true;
    public VoiceNoiseSuppressionLevel NoiseSuppressionLevel { get; init; } = VoiceNoiseSuppressionLevel.High;
    public bool AutomaticGainControlEnabled { get; init; } = true;
    public bool HighPassFilterEnabled { get; init; }
    public bool PreAmplifierEnabled { get; init; }
    public float PreAmplifierGain { get; init; } = 1;

    /// <summary>Resolves a combined microphone configuration without stacking WebRTC and neural suppression.</summary>
    public WebRtcProcessingSettings WithExclusiveNoiseSuppression(bool neuralSuppressionEnabled)
    {
        return neuralSuppressionEnabled && NoiseSuppressionEnabled
            ? this with { NoiseSuppressionEnabled = false }
            : this;
    }

    public void Validate()
    {
        if (!Enum.IsDefined(NoiseSuppressionLevel) ||
            EchoDelayMilliseconds is < 0 or > 500 || !float.IsFinite(PreAmplifierGain) ||
            PreAmplifierGain is < 0.1f or > 10f)
            throw new ArgumentOutOfRangeException(nameof(WebRtcProcessingSettings),
                "Invalid microphone processing settings.");
    }
}
