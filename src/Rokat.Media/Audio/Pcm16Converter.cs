using System.Buffers.Binary;

namespace Rokat.Media.Audio;

/// <summary>Converts normalized interleaved float PCM into signed 16-bit PCM.</summary>
public static class Pcm16Converter
{
    public static short[] ToInt16(ReadOnlySpan<float> samples)
    {
        var converted = new short[samples.Length];
        ToInt16(samples, converted);
        return converted;
    }

    /// <summary>Writes PCM into a caller-owned buffer so media publishers can reuse storage through native acknowledgement.</summary>
    public static void ToInt16(ReadOnlySpan<float> samples, Span<short> converted)
    {
        if (converted.Length < samples.Length)
            throw new ArgumentException("The PCM destination must hold every input sample.", nameof(converted));
        for (var index = 0; index < samples.Length; index++)
            converted[index] = Quantize(samples[index]);
    }

    /// <summary>Writes the same PCM samples in little-endian byte order without allocating an intermediate sample buffer.</summary>
    public static void ToLittleEndian(ReadOnlySpan<float> samples, Span<byte> converted)
    {
        if (converted.Length / sizeof(short) < samples.Length)
            throw new ArgumentException("The PCM destination must hold every input sample.", nameof(converted));
        for (var index = 0; index < samples.Length; index++)
            BinaryPrimitives.WriteInt16LittleEndian(converted.Slice(index * sizeof(short), sizeof(short)),
                Quantize(samples[index]));
    }

    private static short Quantize(float sample)
    {
        if (!float.IsFinite(sample)) return 0;
        sample = Math.Clamp(sample, -1f, 1f);
        // Calls and recorded messages share full scale (-32768/+32767) and round midpoint samples away from zero.
        var scaled = sample < 0f ? sample * 32768f : sample * 32767f;
        return (short)Math.Clamp(MathF.Round(scaled, MidpointRounding.AwayFromZero), short.MinValue, short.MaxValue);
    }
}
