using Rokat.Media.Audio;

namespace Rokat.Desktop.ViewModels.Voice;

/// <summary>Builds normalized audio processing settings from the sound controls.</summary>
internal static class AudioProcessingSettingsFactory
{
    public static WebRtcProcessingSettings Create(bool echo, double delay, bool noise, bool gain,
        bool highPass, bool preAmplifier, double preAmplifierGain, bool dpdfNet, VoiceNoiseSuppressionLevel normalLevel) => new WebRtcProcessingSettings
        {
            EchoCancellationEnabled = echo,
            EchoDelayMilliseconds = (int)Math.Clamp(delay, 0, 500),
            NoiseSuppressionEnabled = noise,
            NoiseSuppressionLevel = normalLevel,
            AutomaticGainControlEnabled = gain,
            HighPassFilterEnabled = highPass,
            PreAmplifierEnabled = preAmplifier,
            PreAmplifierGain = (float)Math.Clamp(preAmplifierGain, 0.1, 10)
        }.WithExclusiveNoiseSuppression(dpdfNet);
}
