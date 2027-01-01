namespace Rokat.Media.Audio;

/// <summary>Measures one normalized PCM block before or after microphone processing without retaining audio.</summary>
public readonly record struct MicrophoneSignal(float Rms, float Peak, bool Clipped)
{
    public static MicrophoneSignal Measure(ReadOnlySpan<float> samples)
    {
        double energy = 0;
        var peak = 0f;
        var consecutivePeaks = 0;
        var clipped = false;
        foreach (var sample in samples)
        {
            var value = float.IsFinite(sample) ? Math.Abs(sample) : 0;
            energy += (double)value * value;
            peak = Math.Max(peak, value);
            consecutivePeaks = value >= 0.999f ? consecutivePeaks + 1 : 0;
            clipped |= consecutivePeaks >= 3;
        }

        return new MicrophoneSignal(samples.IsEmpty ? 0 : (float)Math.Sqrt(energy / samples.Length), peak, clipped);
    }
}
