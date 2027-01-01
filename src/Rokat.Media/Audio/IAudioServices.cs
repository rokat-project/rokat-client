using Rokat.Media.Capture;
using Rokat.Media.Frames;

namespace Rokat.Media.Audio;

public interface IAudioDeviceService
{
    Task<IReadOnlyList<CaptureSource>> GetInputDevicesAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<CaptureSource>> GetOutputDevicesAsync(CancellationToken cancellationToken = default);
}

/// <summary>Only microphone PCM enters speech processing. Screen audio is a separate publication.</summary>
public interface IVoiceProcessor : IDisposable
{
    /// <summary>Unknown processors conservatively retain the reference until they declare that it is unnecessary.</summary>
    bool RequiresPlaybackReference => true;

    event EventHandler? PlaybackReferenceRequirementChanged
    {
        add { }
        remove { }
    }

    /// <summary>Processes microphone audio and returns its cleaned trailing 20 ms RMS before automatic or output gain.</summary>
    float ProcessMicrophone(AudioFrame frame);

    void AddPlaybackReference(AudioFrame frame);

    /// <summary>Discards echo history from the previous speaker path.</summary>
    void ResetPlaybackReference()
    {
    }
}

/// <summary>Shares a processor's 48 kHz algorithmic delay with a downstream gate and stabilizes it while speech lookahead is enabled.</summary>
public interface IVoiceProcessingLatencyControl
{
    int MicrophoneLatencySamples { get; }
    void SetFixedMicrophoneLatency(bool enabled);
}
