using Rokat.Media.Frames;

namespace Rokat.Media.Audio;

/// <summary>Attenuates energy-based pauses or gates VAD-confirmed speech with bounded lookahead and smooth edges.</summary>
public sealed class MicrophoneActivationGate
{
    private const float InitialThresholdDbfs = -55;
    private const float NoiseMarginDb = 8;
    private const float HysteresisDb = 3;
    private const double HoldSeconds = 0.2;
    private const double SpeechHoldSeconds = 0.4;
    private const double NoiseEstimateSeconds = 5;
    private const double StableBackgroundSeconds = 2;
    private const float StableBackgroundRangeDb = 3;
    private const float MaximumBackgroundDbfs = -45;
    private static readonly float PauseGain = MathF.Pow(10, -18f / 20);
    private MicrophoneActivationSettings? _settings;
    private double _holdSeconds;
    private float _envelope = PauseGain;
    private float _noiseFloorDbfs = InitialThresholdDbfs - NoiseMarginDb;
    private double _stableSeconds;
    private float _stableMinimumDbfs;
    private float _stableMaximumDbfs;
    private readonly MicrophonePeakLimiter _limiter = new();
    public const int SpeechLookaheadMilliseconds = 64;
    private readonly float[] _speechDelay = new float[48_000 * SpeechLookaheadMilliseconds / 1_000];
    private int _speechDelayPosition;
    public bool IsOpen { get; private set; }

    public static float MeasurePeak(ReadOnlySpan<float> samples)
    {
        var peak = 0f;
        foreach (ref readonly var sample in samples)
            if (float.IsFinite(sample))
                peak = Math.Max(peak, Math.Abs(sample));
        return peak;
    }

    /// <summary>Limits gain, then opens a smooth gate with 64 ms total lookahead including the processor's existing delay.</summary>
    public void Process(AudioFrame frame, float gain, MicrophoneActivationSettings settings, float activationRms,
        bool speechDetected = false, int processingLatencySamples = 0)
    {
        if (_settings is null || _settings.Enabled != settings.Enabled ||
            _settings.SpeechActivationEnabled != settings.SpeechActivationEnabled)
        {
            Reset();
            _envelope = settings.SpeechActivationEnabled ? 0 : settings.Enabled ? PauseGain : 1;
        }

        // Changing VAD sensitivity keeps queued PCM and the current envelope intact.
        _settings = settings;

        _limiter.Process(frame, gain);
        var samples = frame.Samples.Span;
        if (gain == 0)
        {
            Reset();
            return;
        }

        if (settings is { Enabled: false, SpeechActivationEnabled: false })
        {
            IsOpen = true;
            _envelope = 1;
            return;
        }

        var duration = (double)samples.Length / frame.Channels / frame.SampleRate;
        if (settings.SpeechActivationEnabled)
        {
            if (frame.SampleRate != 48_000 || frame.Channels != 1)
                throw new ArgumentException("Speech activation requires normalized 48 kHz mono PCM.", nameof(frame));
            if (speechDetected)
            {
                IsOpen = true;
                _holdSeconds = SpeechHoldSeconds;
            }
            else
            {
                _holdSeconds = Math.Max(0, _holdSeconds - duration);
                IsOpen = _holdSeconds > 0;
            }

            var remainingDelay = _speechDelay.Length -
                                 Math.Clamp(processingLatencySamples + _limiter.LatencySamples, 0, _speechDelay.Length);
            for (var i = 0; i < samples.Length; i++)
            {
                var readPosition = (_speechDelayPosition + _speechDelay.Length - remainingDelay) % _speechDelay.Length;
                var pending = remainingDelay == 0 ? samples[i] : _speechDelay[readPosition];
                _speechDelay[_speechDelayPosition] = samples[i];
                samples[i] = pending;
                _speechDelayPosition = (_speechDelayPosition + 1) % _speechDelay.Length;
            }

            ApplyEnvelope(samples, frame.SampleRate, frame.Channels, IsOpen ? 1 : 0, 0);
            return;
        }

        var levelDbfs = float.IsFinite(activationRms) && activationRms > 0
            ? Math.Clamp(20 * MathF.Log10(activationRms), -96, 0)
            : -96;
        ObserveStableBackground(levelDbfs, duration);
        var openingDbfs = Math.Clamp(_noiseFloorDbfs + NoiseMarginDb, -60, -45);
        var thresholdDbfs = openingDbfs - (IsOpen ? HysteresisDb : 0);
        if (levelDbfs >= thresholdDbfs)
        {
            IsOpen = true;
            _holdSeconds = HoldSeconds;
        }
        else
        {
            _holdSeconds = Math.Max(0, _holdSeconds - duration);
            if (_holdSeconds <= 0) IsOpen = false;
        }

        // Learn pauses, or a conservative low-level stationary floor observed for
        // two seconds. The latter allows a newly started fan to stop holding the
        // detector open forever. Varying/stronger speech and clicks reset that candidate.
        var stableBackground = _stableSeconds >= StableBackgroundSeconds;
        if ((!IsOpen && levelDbfs < openingDbfs - HysteresisDb) || stableBackground)
        {
            var blend = (float)(1 - Math.Exp(-duration / NoiseEstimateSeconds));
            var floor = stableBackground ? Math.Min(levelDbfs, _stableMinimumDbfs) : levelDbfs;
            _noiseFloorDbfs += (floor - _noiseFloorDbfs) * blend;
        }

        ApplyEnvelope(samples, frame.SampleRate, frame.Channels, IsOpen ? 1 : PauseGain, PauseGain);
    }

    /// <summary>Erases buffered microphone audio at privacy gates, capture gaps and mode boundaries.</summary>
    public void Reset()
    {
        IsOpen = false;
        _holdSeconds = 0;
        _envelope = 0;
        _noiseFloorDbfs = InitialThresholdDbfs - NoiseMarginDb;
        _stableSeconds = 0;
        Array.Clear(_speechDelay);
        _speechDelayPosition = 0;
        _limiter.Reset();
    }

    private void ApplyEnvelope(Span<float> samples, int sampleRate, int channels, float target, float minimum)
    {
        var rampSeconds = IsOpen ? 0.005f : 0.08f;
        var step = (1 - minimum) / Math.Max(1, sampleRate * rampSeconds);
        for (var i = 0; i < samples.Length; i += channels)
        {
            _envelope = IsOpen ? Math.Min(target, _envelope + step) : Math.Max(target, _envelope - step);
            for (var channel = 0; channel < channels; channel++) samples[i + channel] *= _envelope;
        }
    }

    private void ObserveStableBackground(float levelDbfs, double duration)
    {
        if (levelDbfs > MaximumBackgroundDbfs)
        {
            _stableSeconds = 0;
            return;
        }

        var minimum = Math.Min(_stableMinimumDbfs, levelDbfs);
        var maximum = Math.Max(_stableMaximumDbfs, levelDbfs);
        if (_stableSeconds <= 0 || maximum - minimum > StableBackgroundRangeDb)
        {
            _stableMinimumDbfs = levelDbfs;
            _stableMaximumDbfs = levelDbfs;
            _stableSeconds = duration;
            return;
        }

        _stableMinimumDbfs = minimum;
        _stableMaximumDbfs = maximum;
        _stableSeconds = Math.Min(StableBackgroundSeconds, _stableSeconds + duration);
    }
}
