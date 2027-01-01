using System.Buffers;
using Rokat.Media.Frames;

namespace Rokat.Media.Audio;

/// <summary>Owns a remote media track's bounded PCM queue, channel conversion, gain, and diagnostics.</summary>
internal sealed class MiniAudioPlaybackTrack(int sampleRate, int channels, int maxSamples, bool adaptiveRebuffer)
    : IDisposable
{
    private readonly DiagnosticAudioQueue _queue = new(sampleRate, channels, maxSamples, adaptiveRebuffer);
    private readonly Lock _sync = new();
    private TimeSpan? _nextTimestamp;
    private int _disposed;
    private float _gain = 1f;

    public int SamplesAvailable => _queue.SamplesAvailable;
    public long OverflowCount => _queue.OverflowCount;
    public long UnderrunCount => _queue.UnderrunCount;
    public long DroppedSamples => _queue.DroppedSamples;

    public void SetGain(float gain) => Volatile.Write(ref _gain, gain);

    public void Enqueue(AudioFrame frame, AudioPlaybackMixerOptions options)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (frame.SampleRate != options.SampleRate)
                throw new ArgumentException($"Audio frame sample rate must be {options.SampleRate} Hz.", nameof(frame));
            if (frame.Channels is not (1 or 2))
                throw new ArgumentException("Playback accepts mono or stereo frames.", nameof(frame));
            if (frame.Samples.Length % frame.Channels != 0)
                throw new ArgumentException("Audio frame sample count must align with its channel count.",
                    nameof(frame));
            var required = checked(frame.Samples.Length / frame.Channels * options.Channels);
            if (required > maxSamples)
                throw new ArgumentException("Audio frame exceeds the playback queue budget.", nameof(frame));
            var discontinuity = _nextTimestamp is { } expected &&
                                Math.Abs((frame.Timestamp - expected).TotalSeconds) > 0.5 / frame.SampleRate;
            _nextTimestamp = frame.Timestamp + TimeSpan.FromSeconds(
                frame.Samples.Length / (double)(frame.SampleRate * frame.Channels));
            if (frame.Channels == options.Channels)
            {
                _queue.AddSamples(frame.Samples.Span, discontinuity);
                return;
            }

            var converted = ArrayPool<float>.Shared.Rent(required);
            try
            {
                var input = frame.Samples.Span;
                switch (frame.Channels)
                {
                    case 1 when options.Channels == 2:
                        for (var index = 0; index < input.Length; index++)
                            converted[index * 2] = converted[index * 2 + 1] = input[index];
                        break;
                    case 2 when options.Channels == 1:
                        for (var index = 0; index < input.Length; index += 2)
                            converted[index / 2] = (input[index] + input[index + 1]) * 0.5f;
                        break;
                    default:
                        throw new ArgumentException("Unsupported playback channel conversion.", nameof(frame));
                }
                _queue.AddSamples(converted.AsSpan(0, required), discontinuity);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(converted);
            }
        }
    }

    public void Render(Span<float> destination)
    {
        var gain = Volatile.Read(ref _gain);
        if (channels == 2) gain *= 0.70710677f;
        _queue.Render(destination, gain);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_sync) _queue.Dispose();
    }
}
