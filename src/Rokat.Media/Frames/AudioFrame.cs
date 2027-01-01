using System.Buffers;

namespace Rokat.Media.Frames;

/// <summary>Owns interleaved float PCM samples. The consumer disposes the frame or transfers ownership.</summary>
public sealed class AudioFrame(
    IMemoryOwner<float> samples,
    int sampleCount,
    int sampleRate,
    int channels,
    TimeSpan timestamp,
    long capturePrivacyEpoch = 0) : IDisposable
{
    public Memory<float> Samples { get; } = samples.Memory[..sampleCount];
    public int SampleRate { get; } = sampleRate;
    public int Channels { get; } = channels;
    public TimeSpan Timestamp { get; } = timestamp;
    public long CapturePrivacyEpoch { get; } = capturePrivacyEpoch;
    public long? TransmitPermitRevision { get; internal set; }
    public long? TransmitPermitBindingRevision { get; internal set; }
    public long? CaptureTransmitPermitRevision { get; init; }
    public long? CaptureTransmitPermitBindingRevision { get; init; }

    public void Dispose()
    {
        samples.Dispose();
    }
}
