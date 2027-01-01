namespace Rokat.Media.Audio;

/// <summary>Limits linked PCM channels with a 3 ms anticipatory gain ramp, bounded history and smooth release.</summary>
public sealed class LookaheadPeakLimiter
{
    private const int LookaheadMilliseconds = 3;
    public const float Ceiling = 0.8912509f; // -1 dBFS
    private const double ReleaseSeconds = 0.08;
    private float[] _delay = [];
    private double[] _peakBounds = [];
    private long[] _peakIndices = [];
    private int _sampleRate;
    private int _channels;
    private int _position;
    private int _peakHead;
    private int _peakCount;
    private long _sampleIndex;
    private double _gain = 1;
    private float _volume = float.NaN;

    public int LatencySamplesPerChannel { get; private set; }
    public float ReductionDb { get; private set; }

    public static int GetLatencySamples(int sampleRate)
    {
        return Math.Max(1, sampleRate * LookaheadMilliseconds / 1_000);
    }

    /// <summary>Processes interleaved PCM without allocations after the format is established; zero volume erases all pending audio.</summary>
    public void Process(Span<float> samples, int sampleRate, int channels, float volume = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        if (channels <= 0 || samples.Length % channels != 0)
            throw new ArgumentOutOfRangeException(nameof(channels));
        if (!float.IsFinite(volume) || volume < 0) throw new ArgumentOutOfRangeException(nameof(volume));
        if (volume == 0)
        {
            samples.Clear();
            Reset();
            return;
        }

        if (_sampleRate != sampleRate || _channels != channels) Configure(sampleRate, channels);
        if (!float.IsFinite(_volume)) _volume = volume;
        var attackStep = 1d / LatencySamplesPerChannel;
        var releaseStep = 1d / (sampleRate * ReleaseSeconds);
        var volumeStep = (float)attackStep;
        var minimumGain = 1d;
        for (var offset = 0; offset < samples.Length; offset += channels)
        {
            _volume += Math.Clamp(volume - _volume, -volumeStep, volumeStep);
            var peak = 0f;
            var delayOffset = _position * channels;
            for (var channel = 0; channel < channels; channel++)
            {
                var input = samples[offset + channel] * _volume;
                if (!float.IsFinite(input)) input = 0;
                peak = Math.Max(peak, Math.Abs(input));
                samples[offset + channel] = _delay[delayOffset + channel];
                _delay[delayOffset + channel] = input;
            }

            var outputIndex = _sampleIndex - LatencySamplesPerChannel;
            while (_peakCount > 0 && _peakIndices[_peakHead] < outputIndex)
            {
                _peakHead = (_peakHead + 1) % _peakBounds.Length;
                _peakCount--;
            }

            var requiredGain = peak > Ceiling ? Ceiling / peak : 1d;
            // A future peak constrains the present gain by a linear ramp. Its arrival is
            // one full ramp ahead, so even a sudden impulse cannot step the current gain.
            var bound = requiredGain + _sampleIndex * attackStep;
            while (_peakCount > 0)
            {
                var tail = (_peakHead + _peakCount - 1) % _peakBounds.Length;
                if (_peakBounds[tail] < bound) break;
                _peakCount--;
            }

            var write = (_peakHead + _peakCount) % _peakBounds.Length;
            _peakIndices[write] = _sampleIndex;
            _peakBounds[write] = bound;
            _peakCount++;
            var allowedGain = Math.Clamp(_peakBounds[_peakHead] - outputIndex * attackStep, 0, 1);
            _gain = Math.Min(allowedGain, _gain + releaseStep);
            minimumGain = Math.Min(minimumGain, _gain);
            for (var channel = 0; channel < channels; channel++)
                // The clamp only guards floating-point round-off after anticipatory limiting.
                samples[offset + channel] = Math.Clamp((float)(samples[offset + channel] * _gain), -Ceiling, Ceiling);

            _position = (_position + 1) % LatencySamplesPerChannel;
            _sampleIndex++;
        }

        ReductionDb = (float)(-20 * Math.Log10(Math.Max(0.000001, minimumGain)));
    }

    /// <summary>Discards delayed PCM and envelope history at privacy gates or stream discontinuities.</summary>
    public void Reset()
    {
        Array.Clear(_delay);
        _position = _peakHead = _peakCount = 0;
        _sampleIndex = 0;
        _gain = 1;
        _volume = float.NaN;
        ReductionDb = 0;
    }

    private void Configure(int sampleRate, int channels)
    {
        _sampleRate = sampleRate;
        _channels = channels;
        LatencySamplesPerChannel = GetLatencySamples(sampleRate);
        _delay = new float[checked(LatencySamplesPerChannel * channels)];
        _peakBounds = new double[LatencySamplesPerChannel + 2];
        _peakIndices = new long[_peakBounds.Length];
        Reset();
    }
}
