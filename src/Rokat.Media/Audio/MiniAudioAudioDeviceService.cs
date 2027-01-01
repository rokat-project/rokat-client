using Rokat.Media.Capture;

namespace Rokat.Media.Audio;

/// <summary>Enumerates device identifiers from the MiniAudio owners of microphone capture and playback.</summary>
public sealed class MiniAudioAudioDeviceService(MiniAudioMicrophoneCapture microphone, MiniAudioPlaybackMixer playback)
    : IAudioDeviceService
{
    public Task<IReadOnlyList<CaptureSource>> GetInputDevicesAsync(CancellationToken cancellationToken = default) =>
        microphone.GetSourcesAsync(cancellationToken);

    public Task<IReadOnlyList<CaptureSource>> GetOutputDevicesAsync(CancellationToken cancellationToken = default) =>
        playback.GetOutputDevicesAsync(cancellationToken);
}
