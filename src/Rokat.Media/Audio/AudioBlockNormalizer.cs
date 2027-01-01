using System.Buffers;
using Rokat.Media.Frames;

namespace Rokat.Media.Audio;

/// <summary>Reblocks native PCM callbacks into contiguous 48 kHz, 10 ms mono APM frames.</summary>
public sealed class AudioBlockNormalizer
{
    public const int SamplesPerBlock = 480;
    private readonly float[] _pending = new float[SamplesPerBlock];
    private int _count;
    private TimeSpan _blockTimestamp;
    private TimeSpan? _expectedTimestamp;
    private long? _capturePrivacyEpoch;
    private long? _capturePttRevision;
    private long? _capturePttBindingRevision;

    public bool HadDiscontinuity { get; private set; }

    /// <summary>The caller retains the input; ownership of returned blocks transfers to the caller.</summary>
    public IReadOnlyList<AudioFrame> Append(AudioFrame frame) => AppendArray(frame);

    internal AudioFrame[] AppendArray(AudioFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.SampleRate != 48_000 || frame.Channels is not (1 or 2)
                                       || frame.Samples.Length % frame.Channels != 0 ||
                                       frame.Samples.Length > 48_000 * frame.Channels)
            throw new ArgumentException("Voice PCM must be aligned 48 kHz mono/stereo and at most one second.",
                nameof(frame));

        HadDiscontinuity = _expectedTimestamp is { } expected &&
                           (Math.Abs((frame.Timestamp - expected).TotalSeconds) > 1d / 48_000 ||
                            _capturePrivacyEpoch != frame.CapturePrivacyEpoch ||
                            _capturePttRevision != frame.CaptureTransmitPermitRevision ||
                            _capturePttBindingRevision != frame.CaptureTransmitPermitBindingRevision);
        if (HadDiscontinuity)
        {
            _count = 0;
            Array.Clear(_pending);
        }

        _capturePrivacyEpoch = frame.CapturePrivacyEpoch;
        _capturePttRevision = frame.CaptureTransmitPermitRevision;
        _capturePttBindingRevision = frame.CaptureTransmitPermitBindingRevision;
        _expectedTimestamp =
            frame.Timestamp + TimeSpan.FromSeconds((double)frame.Samples.Length / frame.Channels / 48_000);
        var blockCount = (_count + frame.Samples.Length / frame.Channels) / SamplesPerBlock;
        var result = blockCount == 0 ? Array.Empty<AudioFrame>() : new AudioFrame[blockCount];
        var input = frame.Samples.Span;
        var inputFrames = input.Length / frame.Channels;
        var inputFrame = 0;
        var blockIndex = 0;

        if (_count > 0 && inputFrames > 0)
        {
            var pendingFrames = Math.Min(SamplesPerBlock - _count, inputFrames);
            CopyNormalizedSamples(input, frame.Channels, _pending.AsSpan(_count, pendingFrames));
            _count += pendingFrames;
            inputFrame += pendingFrames;

            if (_count == SamplesPerBlock)
            {
                var owner = MemoryPool<float>.Shared.Rent(SamplesPerBlock);
                _pending.CopyTo(owner.Memory.Span);
                result[blockIndex++] = CreateBlock(owner, _blockTimestamp, frame);
                _count = 0;
            }
        }

        while (inputFrames - inputFrame >= SamplesPerBlock)
        {
            var owner = MemoryPool<float>.Shared.Rent(SamplesPerBlock);
            var destination = owner.Memory.Span[..SamplesPerBlock];
            CopyNormalizedSamples(input[(inputFrame * frame.Channels)..], frame.Channels, destination);
            var timestamp = frame.Timestamp + TimeSpan.FromSeconds((double)inputFrame / 48_000);
            result[blockIndex++] = CreateBlock(owner, timestamp, frame);
            inputFrame += SamplesPerBlock;
        }

        if (inputFrame >= inputFrames) return result;

        if (_count == 0)
            _blockTimestamp = frame.Timestamp + TimeSpan.FromSeconds((double)inputFrame / 48_000);
        var remainingFrames = inputFrames - inputFrame;
        CopyNormalizedSamples(input[(inputFrame * frame.Channels)..], frame.Channels,
            _pending.AsSpan(_count, remainingFrames));
        _count += remainingFrames;
        return result;
    }

    private static void CopyNormalizedSamples(ReadOnlySpan<float> input, int channels, Span<float> output)
    {
        if (channels == 1)
        {
            for (var index = 0; index < output.Length; index++)
                output[index] = NormalizeSample(input[index]);
        }
        else
        {
            for (var index = 0; index < output.Length; index++)
            {
                var offset = index * 2;
                output[index] = NormalizeSample((input[offset] + input[offset + 1]) * 0.5f);
            }
        }
    }

    private static float NormalizeSample(float sample) =>
        float.IsFinite(sample) ? Math.Clamp(sample, -1f, 1f) : 0f;

    private static AudioFrame CreateBlock(IMemoryOwner<float> owner, TimeSpan timestamp, AudioFrame source) =>
        new(owner, SamplesPerBlock, 48_000, 1, timestamp, source.CapturePrivacyEpoch)
        {
            CaptureTransmitPermitRevision = source.CaptureTransmitPermitRevision,
            CaptureTransmitPermitBindingRevision = source.CaptureTransmitPermitBindingRevision
        };

    /// <summary>Discards a partial block at a device or capture boundary.</summary>
    public void Reset()
    {
        _count = 0;
        Array.Clear(_pending);
        _capturePrivacyEpoch = null;
        _capturePttRevision = null;
        _capturePttBindingRevision = null;
        _expectedTimestamp = null;
        HadDiscontinuity = false;
    }
}
