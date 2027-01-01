using System.Numerics;

namespace Rokat.Media.Audio;

/// <summary>
/// Computes DPDFNet's 960-point transform directly as 64 × 5 × 3. Coefficients are
/// shared, while each audio stream owns its small reusable workspace. The inverse
/// retains Matlab scaling.
/// </summary>
internal sealed class DpdfNetFourierTransform
{
    private const int Samples = 960;
    private const int PartBits = 6;
    private const int PartSamples = 1 << PartBits;
    private const int Branches = Samples / PartSamples;
    private const double SqrtThreeOverTwo = 0.86602540378443864676;
    private static readonly int[] BitReversedIndices = CreateBitReversedIndices();
    private static readonly Complex[] PartRoots = CreatePartRoots();
    private static readonly Complex[] Twiddles = CreateTwiddles();
    private static readonly Complex[] FiveKernel = CreateFiveKernel();
    private static readonly Complex[] FifteenRoots = CreateFifteenRoots();
    private readonly Complex[][] _parts = new Complex[Branches][];
    private readonly Complex[] _frequencies = new Complex[Branches];

    public DpdfNetFourierTransform()
    {
        for (var branch = 0; branch < Branches; branch++)
            _parts[branch] = new Complex[PartSamples];
    }

    public void Forward(Complex[] samples)
    {
        // Decimate the input into 15 interleaved 64-point transforms.
        for (var branch = 0; branch < Branches; branch++)
        {
            var values = _parts[branch];
            for (var index = 0; index < PartSamples; index++)
                values[BitReversedIndices[index]] = samples[Branches * index + branch];
            TransformPart(values);
        }

        for (var bin = 0; bin < PartSamples; bin++)
        {
            for (var branch = 0; branch < Branches; branch++)
                _frequencies[branch] = _parts[branch][bin] * Twiddles[branch * PartSamples + bin];

            // Each remaining 15-point transform is three 5-point transforms
            // followed by five radix-3 butterflies, without padding or convolution.
            for (var frequency = 0; frequency < 5; frequency++)
            {
                var a = TransformFive(0, frequency);
                var b = TransformFive(1, frequency) * FifteenRoots[frequency];
                var c = TransformFive(2, frequency) * FifteenRoots[2 * frequency];
                var sum = b + c;
                var middle = a - 0.5 * sum;
                var difference = b - c;
                var rotated = new Complex(difference.Imaginary * SqrtThreeOverTwo,
                    -difference.Real * SqrtThreeOverTwo);
                samples[bin + PartSamples * frequency] = a + sum;
                samples[bin + PartSamples * (frequency + 5)] = middle + rotated;
                samples[bin + PartSamples * (frequency + 10)] = middle - rotated;
            }
        }
    }

    public void Inverse(Complex[] samples)
    {
        // Preserve the inverse convention and apply Matlab's inverse-only scaling.
        for (var index = 0; index < Samples; index++)
            samples[index] = new Complex(samples[index].Imaginary, samples[index].Real);
        Forward(samples);
        const double scale = 1d / Samples;
        for (var index = 0; index < Samples; index++)
            samples[index] = new Complex(samples[index].Imaginary * scale, samples[index].Real * scale);
    }

    private Complex TransformFive(int branch, int frequency)
    {
        var offset = frequency * 5;
        return _frequencies[branch] +
               _frequencies[branch + 3] * FiveKernel[offset + 1] +
               _frequencies[branch + 6] * FiveKernel[offset + 2] +
               _frequencies[branch + 9] * FiveKernel[offset + 3] +
               _frequencies[branch + 12] * FiveKernel[offset + 4];
    }

    private static void TransformPart(Complex[] values)
    {
        for (var width = 2; width <= PartSamples; width <<= 1)
        {
            var halfWidth = width / 2;
            var rootStride = PartSamples / width;
            for (var start = 0; start < PartSamples; start += width)
                for (var index = 0; index < halfWidth; index++)
                {
                    var even = values[start + index];
                    var odd = values[start + index + halfWidth] * PartRoots[index * rootStride];
                    values[start + index] = even + odd;
                    values[start + index + halfWidth] = even - odd;
                }
        }
    }

    private static int[] CreateBitReversedIndices()
    {
        var indices = new int[PartSamples];
        for (var index = 0; index < PartSamples; index++)
        {
            var reversed = 0;
            for (var bit = 0; bit < PartBits; bit++)
            {
                reversed = (reversed << 1) | ((index >> bit) & 1);
            }

            indices[index] = reversed;
        }

        return indices;
    }

    private static Complex[] CreatePartRoots()
    {
        var roots = new Complex[PartSamples / 2];
        for (var index = 0; index < roots.Length; index++)
        {
            var angle = -2 * Math.PI * index / PartSamples;
            roots[index] = new Complex(Math.Cos(angle), Math.Sin(angle));
        }

        return roots;
    }

    private static Complex[] CreateFiveKernel()
    {
        var kernel = new Complex[25];
        for (var frequency = 0; frequency < 5; frequency++)
            for (var index = 0; index < 5; index++)
            {
                var angle = -2 * Math.PI * frequency * index / 5;
                kernel[frequency * 5 + index] = new Complex(Math.Cos(angle), Math.Sin(angle));
            }

        return kernel;
    }

    private static Complex[] CreateTwiddles()
    {
        var twiddles = new Complex[Samples];
        for (var branch = 0; branch < Branches; branch++)
            for (var index = 0; index < PartSamples; index++)
            {
                var angle = -2 * Math.PI * branch * index / Samples;
                twiddles[branch * PartSamples + index] = new Complex(Math.Cos(angle), Math.Sin(angle));
            }

        return twiddles;
    }

    private static Complex[] CreateFifteenRoots()
    {
        var roots = new Complex[Branches];
        for (var index = 0; index < roots.Length; index++)
        {
            var angle = -2 * Math.PI * index / Branches;
            roots[index] = new Complex(Math.Cos(angle), Math.Sin(angle));
        }

        return roots;
    }
}
