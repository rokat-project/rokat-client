using Rokat.Media.Frames;

namespace Rokat.Media.Audio;

/// <summary>Bounded output policy for direct MiniAudio playback.</summary>
public sealed record AudioPlaybackMixerOptions(
    int SampleRate = 48_000,
    int Channels = 2,
    int MaxQueueMilliseconds = 60,
    bool AdaptiveRebuffer = false)
{
    public int MaxSamples => checked(SampleRate * Channels * MaxQueueMilliseconds / 1_000);

    public void Validate()
    {
        if (SampleRate is < 8_000 or > 192_000)
            throw new ArgumentOutOfRangeException(nameof(SampleRate), "Sample rate must be between 8 kHz and 192 kHz.");

        if (Channels is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(Channels), "Playback supports mono or stereo output.");

        if (MaxQueueMilliseconds is < 1 or > 500)
            throw new ArgumentOutOfRangeException(nameof(MaxQueueMilliseconds),
                "The playback queue must be between 1 ms and 500 ms.");
    }
}

/// <summary>
/// Owns the local output graph. Submitted frames are consumed and disposed by the mixer.
/// Each media track has an independent gain and a bounded queue; deafen mutes conversation playback.
/// </summary>
public interface IAudioPlaybackMixer : IAsyncDisposable
{
    bool IsStarted { get; }

    Task StartAsync(string? outputDeviceId = null, CancellationToken cancellationToken = default);

    ValueTask SubmitAsync(string trackId, AudioFrame frame, CancellationToken cancellationToken = default);

    void SetTrackGain(string trackId, float gain);

    void SetDeafened(bool deafened);

    ValueTask StopTrackAsync(string trackId);
}
