namespace Rokat.Media.Audio;

/// <summary>Attenuates isolated mechanical impulses in normalized PTT audio without delaying microphone audio.</summary>
internal sealed class PushToTalkClickSuppressor
{
    private const int SamplesPerMillisecond = 48;
    private const int WindowsPerBlock = 10;
    private const int History = 5;
    private const int AttackWindows = 2;
    private const int DecayWindows = 4;
    private const int RecoverySamples = 4 * SamplesPerMillisecond;
    private const float ClickGain = 0.1f; // −20 dB at the measured impulse.
    private const float MinimumEnergy = 0.00001f;
    private const float BurstEnergyRatio = 1f / 64; // −18 dB relative to the peak.
    private const float MinimumChangeRatio = 0.07f;
    private readonly float[] _history = new float[History];
    private float? _previousSample;
    private int _remaining;

    public void Process(Span<float> samples, bool lastBlock = false)
    {
        // Measure the energy of first differences in 1 ms windows. This favours sharp
        // mechanical attacks over the much smoother peaks of voiced speech.
        Span<float> changes = stackalloc float[History + WindowsPerBlock];
        _history.CopyTo(changes);
        var previous = _previousSample ?? samples[0];
        var peak = History;
        var peakEnergy = 0f;
        var peakStep = 0f;
        for (var i = History; i < changes.Length; i++)
        {
            var window = samples.Slice((i - History) * SamplesPerMillisecond, SamplesPerMillisecond);
            var energy = 0f;
            var change = 0f;
            var largestStep = 0f;
            foreach (var sample in window)
            {
                var delta = sample - previous;
                change += delta * delta;
                largestStep = Math.Max(largestStep, delta * delta);
                energy += sample * sample;
                previous = sample;
            }

            changes[i] = change;
            if (!(i == History || change > changes[peak])) continue;

            peak = i;
            peakEnergy = energy;
            peakStep = largestStep;
        }

        _previousSample = previous;
        if (peakEnergy > MinimumEnergy && changes[peak] > MinimumEnergy &&
            changes[peak] > MinimumChangeRatio * peakEnergy &&
            IsIsolated(changes, peak, peakStep))
        {
            // Bound the burst so a neighbouring syllable can recover quickly.
            var threshold = changes[peak] * BurstEnergyRatio;
            var onset = peak;
            while (onset > History && onset > peak - AttackWindows && changes[onset - 1] > threshold) onset--;
            var end = peak + DecayWindows;
            for (var i = peak + 1; i < Math.Min(end, changes.Length); i++)
                if (changes[i] < threshold)
                {
                    end = i;
                    break;
                }

            ApplyGain(samples, lastBlock, (onset - History) * SamplesPerMillisecond, (end - History) * SamplesPerMillisecond);
        }
        else if (_remaining > 0)
        {
            ApplyGain(samples, lastBlock);
        }

        changes[^History..].CopyTo(_history);
    }

    private static bool IsIsolated(ReadOnlySpan<float> changes, int peak, float peakStep)
    {
        // Leave 2 ms for the attack to straddle windows. Look for an abrupt
        // rise above the previous 3 ms, then a short decay within this block.
        var baseline = (changes[peak - 5] + changes[peak - 4] + changes[peak - 3]) / 3;
        if (baseline * 18 > changes[peak]) return false;

        // A sustained consonant can start late in the block. When we cannot
        // confirm decay, require a single sharp step to dominate the attack.
        if (peak + DecayWindows >= changes.Length)
            return changes[peak - AttackWindows] * 5 <= changes[peak] &&
                   (changes[^1] * 2 < changes[peak] || peakStep * 7 > changes[peak]);
        for (var i = peak + DecayWindows; i < changes.Length; i++)
            if (changes[i] * 3 > changes[peak]) return false;
        return true;
    }

    private void ApplyGain(Span<float> samples, bool lastBlock, int start = -1, int end = 0)
    {
        // Ramp down over the preceding millisecond when available.
        // Recovery can continue across blocks without replaying any PCM.
        for (var i = 0; i < samples.Length; i++)
        {
            if (i == start) _remaining = Math.Max(_remaining, end - start + RecoverySamples);
            var strength = Math.Min(1, _remaining / (float)RecoverySamples);
            if (i < start && start - i <= SamplesPerMillisecond)
                strength = Math.Max(strength, 1 - (start - i) / (float)SamplesPerMillisecond);
            // Reach unity before bypassing the detector so its cutoff cannot create a new click.
            if (lastBlock) strength = Math.Min(strength, (samples.Length - 1 - i) / (float)RecoverySamples);
            samples[i] *= 1 - (1 - ClickGain) * strength;
            if (_remaining > 0) _remaining--;
        }
    }

    public void Reset()
    {
        Array.Clear(_history);
        _previousSample = null;
        _remaining = 0;
    }
}
