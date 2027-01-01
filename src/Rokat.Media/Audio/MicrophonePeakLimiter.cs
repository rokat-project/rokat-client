using Rokat.Media.Frames;

namespace Rokat.Media.Audio;

/// <summary>Applies smoothed microphone volume and anticipatory peak protection with a 3 ms delay and −1 dBFS ceiling.</summary>
public sealed class MicrophonePeakLimiter
{
    private readonly LookaheadPeakLimiter _limiter = new();

    public int LatencySamples => _limiter.LatencySamplesPerChannel;

    public void Process(AudioFrame frame, float volume)
    {
        _limiter.Process(frame.Samples.Span, frame.SampleRate, frame.Channels, volume);
    }

    public void Reset()
    {
        _limiter.Reset();
    }
}
