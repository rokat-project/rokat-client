namespace Rokat.Media.Audio;

/// <summary>Stores bounded interleaved PCM and adapts the refill reserve after playback underruns.</summary>
internal sealed class DiagnosticAudioQueue(int sampleRate, int channels, int maxSamples, bool adaptiveRebuffer = false)
    : IDisposable
{
    private const int RecoveryAfterSeconds = 8;
    private const int ProbeEverySeconds = 1;
    private const float SilenceAmplitude = 0.0001f;
    private readonly Lock _sync = new();
    private readonly float[] _queue = new float[maxSamples];
    private readonly float[] _lastOutput = new float[channels];
    private readonly float[] _fadeFrom = new float[channels];
    private readonly Queue<long> _discontinuities = new();
    private readonly int _transitionFrames = Math.Max(1, sampleRate * 3 / 1000);
    private readonly int _reserveStep = sampleRate / 50 * channels;
    private readonly int _minimumReserve = Math.Min(maxSamples, sampleRate / 50 * channels);
    // Leave space for two Opus frames when a late scheduler wake delivers both together.
    private readonly int _maximumReserve = Math.Clamp(maxSamples - sampleRate / 50 * channels * 2,
        Math.Min(maxSamples, sampleRate / 50 * channels), sampleRate / 50 * channels * 3);
    private readonly long _recoverySamples = (long)sampleRate * channels * RecoveryAfterSeconds;
    private readonly int _probeInterval = sampleRate * channels * ProbeEverySeconds;
    private int _refillReserve = Math.Min(maxSamples, sampleRate / 50 * channels);
    private int _refillWaitSamples;
    private long _healthySamples = long.MaxValue;
    private long _samplesUntilProbe;
    private int _readIndex;
    private int _writeIndex;
    private int _available;
    private long _overflows;
    private long _underruns;
    private long _droppedSamples;
    private long _consumedSamples;
    private bool _buffering = true;
    private bool _discontinuity;
    private int _transitionRemaining;
    private bool _disposed;

    public int SamplesAvailable
    {
        get
        {
            lock (_sync) return _available;
        }
    }

    public long OverflowCount => Interlocked.Read(ref _overflows);
    public long UnderrunCount => Interlocked.Read(ref _underruns);
    public long DroppedSamples => Interlocked.Read(ref _droppedSamples) / channels;

    public void Render(Span<float> destination, float gain)
    {
        if (destination.IsEmpty) return;
        lock (_sync)
        {
            if (_disposed) return;

            var count = destination.Length / channels * channels;
            // Resume with normal headroom after a longer outage instead of extending its silence.
            if (_buffering && _available < (_refillWaitSamples >= _reserveStep * 2 ? _minimumReserve : _refillReserve))
            {
                if (_refillReserve > _minimumReserve && _refillWaitSamples < _reserveStep * 2)
                    _refillWaitSamples += count;
                Array.Clear(_lastOutput);
            }
            else
            {
                if (_refillReserve > _minimumReserve && !_buffering && !_discontinuity)
                    RecoverReserve(count);

                if (_buffering || _discontinuity)
                {
                    _lastOutput.CopyTo(_fadeFrom, 0);
                    _transitionRemaining = _transitionFrames;
                    _buffering = false;
                    _discontinuity = false;
                }

                var read = Math.Min(count, _available);
                read -= read % channels;
                var framesRead = read / channels;
                var outputFrames = count / channels;
                var fadeFrames = read < count ? Math.Min(framesRead, _transitionFrames) : 0;
                var fadeStart = framesRead - fadeFrames;
                var queueIndex = _readIndex;
                var lastOutputFrame = outputFrames - 1;
                for (var index = 0; index < framesRead; index++)
                {
                    var position = _consumedSamples + index * channels;
                    while (_discontinuities.TryPeek(out var boundary) && boundary <= position)
                    {
                        _discontinuities.Dequeue();
                        _lastOutput.CopyTo(_fadeFrom, 0);
                        _transitionRemaining = _transitionFrames;
                    }

                    var weight = _transitionRemaining > 0
                        ? 1f - _transitionRemaining / (float)_transitionFrames
                        : 1;
                    for (var channel = 0; channel < channels; channel++)
                    {
                        var offset = index * channels + channel;
                        var sample = _fadeFrom[channel] * (1 - weight) + _queue[queueIndex] * weight;
                        _lastOutput[channel] = sample;
                        var renderSample = sample;
                        if (index >= fadeStart)
                        {
                            var fadeIndex = index - fadeStart;
                            renderSample *= (fadeFrames - fadeIndex - 1f) / fadeFrames;
                        }
                        destination[offset] += renderSample * gain;

                        queueIndex++;
                        if (queueIndex == _queue.Length) queueIndex = 0;
                    }

                    if (_transitionRemaining > 0) _transitionRemaining--;
                }

                _consumedSamples += read;
                _readIndex = queueIndex;
                _available -= read;
                if (read < count)
                {
                    if (read > 0) Array.Clear(_lastOutput);
                    Interlocked.Increment(ref _underruns);
                    if (adaptiveRebuffer)
                    {
                        if (_healthySamples < _recoverySamples)
                            _refillReserve = Math.Min(_maximumReserve, _refillReserve + _reserveStep);
                        _healthySamples = 0;
                        _refillWaitSamples = 0;
                        _samplesUntilProbe = _recoverySamples;
                    }
                    _buffering = true;
                }
                else if (_healthySamples < _recoverySamples)
                    _healthySamples += count;

                if (read == 0)
                {
                    var silenceFadeFrames = Math.Min(outputFrames, _transitionFrames);
                    for (var index = 0; index < silenceFadeFrames; index++)
                    {
                        for (var channel = 0; channel < channels; channel++)
                        {
                            var sample = _lastOutput[channel] * (silenceFadeFrames - index - 1f) / silenceFadeFrames;
                            destination[index * channels + channel] += sample * gain;
                            if (index == lastOutputFrame) _lastOutput[channel] = sample;
                        }
                    }

                    if (outputFrames > silenceFadeFrames) Array.Clear(_lastOutput);
                }

                if (count < channels) Array.Clear(_lastOutput);
            }

            destination[count..].Clear();
        }
    }

    private void RecoverReserve(int renderSamples)
    {
        _samplesUntilProbe -= renderSamples;
        if (_samplesUntilProbe > 0 ||
            _available < Math.Max(_refillReserve, renderSamples + _reserveStep)) return;

        _samplesUntilProbe = _probeInterval;
        if (!IsSilent(_lastOutput) ||
            (_discontinuities.TryPeek(out var boundary) && boundary < _consumedSamples + _reserveStep)) return;
        var first = Math.Min(_reserveStep, _queue.Length - _readIndex);
        if (!IsSilent(_queue.AsSpan(_readIndex, first)) ||
            !IsSilent(_queue.AsSpan(0, _reserveStep - first))) return;

        _readIndex = (_readIndex + _reserveStep) % _queue.Length;
        _available -= _reserveStep;
        _consumedSamples += _reserveStep;
        _refillReserve = Math.Max(_minimumReserve, _refillReserve - _reserveStep);
    }

    private static bool IsSilent(ReadOnlySpan<float> samples)
    {
        foreach (var sample in samples)
            if (!(Math.Abs(sample) <= SilenceAmplitude)) return false;
        return true;
    }

    public void AddSamples(ReadOnlySpan<float> samples, bool discontinuity = false)
    {
        if (samples.IsEmpty) return;
        if (samples.Length > maxSamples || samples.Length % channels != 0)
            throw new ArgumentException("PCM must fit the queue and contain complete interleaved frames.",
                nameof(samples));
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var excess = _available + samples.Length - maxSamples;
            if (excess > 0)
            {
                excess = (excess + channels - 1) / channels * channels;
                var retired = SkipRaw(excess);
                _consumedSamples += retired;
                while (_discontinuities.TryPeek(out var boundary) && boundary <= _consumedSamples)
                    _discontinuities.Dequeue();
                Interlocked.Add(ref _droppedSamples, retired);
                Interlocked.Increment(ref _overflows);
                _discontinuity = true;
            }

            if (discontinuity) _discontinuities.Enqueue(_consumedSamples + _available);
            WriteRaw(samples);
        }
    }

    private int SkipRaw(int count)
    {
        count = Math.Min(count, _available);
        count -= count % channels;
        _readIndex = (_readIndex + count) % _queue.Length;
        _available -= count;
        return count;
    }

    private void WriteRaw(ReadOnlySpan<float> samples)
    {
        var first = Math.Min(samples.Length, _queue.Length - _writeIndex);
        samples[..first].CopyTo(_queue.AsSpan(_writeIndex));
        samples[first..].CopyTo(_queue);
        _writeIndex = (_writeIndex + samples.Length) % _queue.Length;
        _available += samples.Length;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            Array.Clear(_queue);
            _available = 0;
        }
    }
}
