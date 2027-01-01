namespace Rokat.Media.Audio;

/// <summary>Limits the mixed output with a linked-channel lookahead envelope before rendering and the AEC reference tap.</summary>
public sealed class OutputPeakLimiter(int sampleRate = 48_000)
{
    private readonly LookaheadPeakLimiter _limiter = new();
    private int _resetVersion;
    private int _processedResetVersion;

    public float ReductionDb => _limiter.ReductionDb;

    public float Gain
    {
        get => Volatile.Read(ref field);
        set
        {
            if (!float.IsFinite(value) || value is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(value));
            var previous = Interlocked.Exchange(ref field, value);
            if (value == 0 && previous != 0) Interlocked.Increment(ref _resetVersion);
        }
    } = 1;

    public void Process(Span<float> buffer, int channels)
    {
        var resetVersion = Volatile.Read(ref _resetVersion);
        if (_processedResetVersion != resetVersion)
        {
            _limiter.Reset();
            _processedResetVersion = resetVersion;
        }

        var gain = Gain;
        if (gain == 0)
        {
            buffer.Clear();
            _limiter.Reset();
            return;
        }

        _limiter.Process(buffer, sampleRate, channels, gain);
    }
}
