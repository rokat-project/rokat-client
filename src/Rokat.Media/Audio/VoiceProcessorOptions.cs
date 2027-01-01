namespace Rokat.Media.Audio;

/// <summary>Fixed realtime format used by the microphone APM path.</summary>
public sealed record VoiceProcessorOptions(WebRtcProcessingSettings? WebRtc = null)
{
    public const int SampleRate = 48_000;
    private const int Channels = 1;
    private const int FrameDurationMilliseconds = 10;
    public const int SamplesPerFrame = SampleRate * Channels * FrameDurationMilliseconds / 1_000;
    public WebRtcProcessingSettings ProcessingSettings => WebRtc ?? WebRtcProcessingSettings.Default;

    public void Validate()
    {
        ProcessingSettings.Validate();
    }
}
