namespace Rokat.Media.Audio;

public enum VoiceNoiseSuppressionState
{
    Disabled,
    Pending,
    Active,
    Unavailable
}

/// <summary>Requests DPDFNet2 microphone suppression at the next audio block, never on the caller's UI thread.</summary>
public interface IVoiceNoiseSuppressionControl
{
    event EventHandler? NoiseSuppressionChanged;
    VoiceNoiseSuppressionState NoiseSuppressionState { get; }
    void SetDpdfNetEnabled(bool enabled);
    void SetDpdfNetAttenuationLimit(double decibels);
    void SetWebRtcSettings(WebRtcProcessingSettings settings);
    void ResetMicrophoneStream();
}
