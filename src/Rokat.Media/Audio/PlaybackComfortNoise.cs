namespace Rokat.Media.Audio;

/// <summary>Fills sustained playback silence with quiet white noise. State belongs to the output callback.</summary>
internal sealed class PlaybackComfortNoise(int sampleRate, int channels)
{
    private const float ActivityThreshold = 0.00031623f; // -70 dBFS peak, before master volume.
    private readonly int _holdFrames = sampleRate * 350 / 1000;
    private readonly float _fadeInStep = 1f / (sampleRate * 0.25f);
    private readonly float _fadeOutStep = 1f / (sampleRate * 0.01f);
    // Uniform noise at -40 dBFS RMS at full scale (-60 at 10%), compensating for stereo attenuation.
    private readonly float _peak = 0.01f * MathF.Sqrt(3 * channels);
    private readonly Random _random = new();
    private volatile float _gain;
    private int _quietFrames;
    private float _level;

    public float Gain
    {
        get => _gain;
        set
        {
            if (!float.IsFinite(value) || value is < 0 or > 1) throw new ArgumentOutOfRangeException(nameof(value));
            _gain = value;
        }
    }

    public void Mix(Span<float> samples, bool deafened)
    {
        var gain = Gain;
        if (deafened || gain == 0)
        {
            _quietFrames = 0;
            _level = 0;
            return;
        }

        for (var offset = 0; offset < samples.Length; offset += channels)
        {
            if (MathF.Abs(samples[offset]) > ActivityThreshold ||
                channels == 2 && MathF.Abs(samples[offset + 1]) > ActivityThreshold)
                _quietFrames = 0;
            if (_quietFrames < _holdFrames)
            {
                _quietFrames++;
                _level = MathF.Max(0, _level - _fadeOutStep);
                if (_level == 0) continue;
            }
            else
                _level = MathF.Min(1, _level + _fadeInStep);

            var noise = (_random.NextSingle() * 2 - 1) * _peak * gain * _level;
            samples[offset] += noise;
            if (channels == 2) samples[offset + 1] += noise;
        }
    }
}
