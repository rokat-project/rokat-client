using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Rokat.Media.Frames;
using SkiaSharp;

namespace Rokat.Media.Capture;

/// <summary>Converts borrowed FlashCap RGB bitmaps directly into a fitted, owned, opaque BGRA frame.</summary>
internal static class BmpFrameScaler
{
    public static VideoFrame Convert(ReadOnlySpan<byte> image, TimeSpan timestamp, int maximumWidth,
        int maximumHeight, int? expectedWidth = null, int? expectedHeight = null)
    {
        const int fileHeaderSize = 14;
        const int minimumInfoSize = 40;
        if (image.Length < fileHeaderSize + minimumInfoSize || image[0] != 'B' || image[1] != 'M')
            throw new NotSupportedException("FlashCap returned an unsupported bitmap container.");

        var infoSize = BinaryPrimitives.ReadInt32LittleEndian(image[14..]);
        var offset = BinaryPrimitives.ReadInt32LittleEndian(image[10..]);
        var sourceWidth = BinaryPrimitives.ReadInt32LittleEndian(image[18..]);
        var signedHeight = BinaryPrimitives.ReadInt32LittleEndian(image[22..]);
        var planes = BinaryPrimitives.ReadUInt16LittleEndian(image[26..]);
        var bitsPerPixel = BinaryPrimitives.ReadUInt16LittleEndian(image[28..]);
        var compression = BinaryPrimitives.ReadInt32LittleEndian(image[30..]);
        if (infoSize < minimumInfoSize || infoSize > image.Length - fileHeaderSize
                                       || offset < fileHeaderSize + infoSize || offset > image.Length
                                       || sourceWidth is < 1 or > 7680 || signedHeight is 0 or < -4320 or > 4320
                                       || planes != 1 || bitsPerPixel is not (24 or 32) || compression != 0)
            throw new NotSupportedException("Only valid uncompressed 24/32-bit FlashCap bitmap frames are supported.");

        var sourceHeight = Math.Abs(signedHeight);
        if ((expectedWidth.HasValue && sourceWidth != expectedWidth)
            || (expectedHeight.HasValue && sourceHeight != expectedHeight))
            throw new NotSupportedException(
                "FlashCap returned dimensions incompatible with the selected raw camera mode.");

        var inputStride = checked((sourceWidth * (bitsPerPixel / 8) + 3) & ~3);
        var inputLength = checked(inputStride * sourceHeight);
        if (image.Length - offset < inputLength)
            throw new InvalidDataException("FlashCap bitmap pixel memory is truncated.");

        var (width, height) = VideoFrameScaler.FitSize(sourceWidth, sourceHeight, maximumWidth, maximumHeight);
        var stride = checked(width * 4);
        var length = checked(stride * height);
        var owner = MemoryPool<byte>.Shared.Rent(length);
        try
        {
            var destination = owner.Memory.Span[..length];
            var source = image.Slice(offset, inputLength);
            if (bitsPerPixel == 32)
                Convert32(source, sourceWidth, sourceHeight, inputStride, signedHeight > 0, destination, width, height,
                    stride);
            else
                Convert24(source, sourceWidth, sourceHeight, inputStride, signedHeight > 0, destination, width, height,
                    stride);
            return new VideoFrame(owner, length, width, height, stride, VideoPixelFormat.Bgra32, timestamp);
        }
        catch
        {
            owner.Dispose();
            throw;
        }
    }

    private static void Convert32(ReadOnlySpan<byte> source, int sourceWidth, int sourceHeight, int sourceStride,
        bool bottomUp, Span<byte> destination, int width, int height, int stride)
    {
        if (sourceWidth == width && sourceHeight == height)
        {
            for (var row = 0; row < height; row++)
                source.Slice((bottomUp ? height - row - 1 : row) * sourceStride, stride)
                    .CopyTo(destination.Slice(row * stride, stride));
            MakeOpaque(destination);
            return;
        }

        // FlashCap owns these pixels. Pin only for synchronous native sampling, then
        // orient the small result; no full-size BGRA copy or native bitmap is allocated.
        VideoFrameScaler.ScalePacked32(source, sourceWidth, sourceHeight, sourceStride, destination, width, height,
            stride, SKColorType.Bgra8888, SKAlphaType.Opaque, "Camera pixel scaling failed.");

        if (bottomUp) FlipAndMakeOpaque(destination, width, height, stride);
        else MakeOpaque(destination);
    }

    private static unsafe void Convert24(ReadOnlySpan<byte> source, int sourceWidth, int sourceHeight, int sourceStride,
        bool bottomUp, Span<byte> destination, int width, int height, int stride)
    {
        if (sourceWidth == width && sourceHeight == height)
        {
            fixed (byte* sourcePointer = source)
            fixed (byte* targetPointer = destination)
            {
                for (var row = 0; row < height; row++)
                {
                    var input = sourcePointer + (bottomUp ? height - row - 1 : row) * sourceStride;
                    var output = (uint*)(targetPointer + row * stride);
                    for (var column = 0; column < width; column++, input += 3)
                        output[column] = (uint)(input[0] | (input[1] << 8) | (input[2] << 16)) | 0xff000000;
                }
            }

            return;
        }

        var horizontal = ArrayPool<Sample>.Shared.Rent(width);
        Sample[]? vertical = null;
        try
        {
            vertical = ArrayPool<Sample>.Shared.Rent(height);
            BuildSamples(horizontal.AsSpan(0, width), sourceWidth, 3, false);
            BuildSamples(vertical.AsSpan(0, height), sourceHeight, sourceStride, bottomUp);
            fixed (byte* sourcePointer = source)
            fixed (byte* targetPointer = destination)
            {
                var sourceAddress = (nint)sourcePointer;
                var targetAddress = (nint)targetPointer;
                var workers = VideoFrameScaler.WorkerCount(width, height, height);
                if (workers == 1)
                    Scale24Rows(sourceAddress, targetAddress, width, stride, horizontal, vertical, 0, height);
                else
                    Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers }, worker =>
                        Scale24Rows(sourceAddress, targetAddress, width, stride, horizontal, vertical,
                            worker * height / workers, (worker + 1) * height / workers));
            }
        }
        finally
        {
            ArrayPool<Sample>.Shared.Return(horizontal);
            if (vertical is not null) ArrayPool<Sample>.Shared.Return(vertical);
        }
    }

    private static void BuildSamples(Span<Sample> samples, int sourceSize, int pixelStride, bool reverse)
    {
        var scale = (double)sourceSize / samples.Length;
        for (var index = 0; index < samples.Length; index++)
        {
            var position = Math.Clamp((index + 0.5) * scale - 0.5, 0, sourceSize - 1);
            var first = (int)position;
            var second = Math.Min(first + 1, sourceSize - 1);
            samples[index] = new Sample((reverse ? sourceSize - first - 1 : first) * pixelStride,
                (reverse ? sourceSize - second - 1 : second) * pixelStride, (float)(position - first));
        }
    }

    private static unsafe void Scale24Rows(nint sourceAddress, nint targetAddress, int width, int stride,
        Sample[] horizontal, Sample[] vertical, int firstRow, int lastRow)
    {
        for (var row = firstRow; row < lastRow; row++)
        {
            var y = vertical[row];
            var top = (byte*)sourceAddress + y.First;
            var bottom = (byte*)sourceAddress + y.Second;
            var output = (uint*)(targetAddress + row * stride);
            for (var column = 0; column < width; column++)
            {
                var x = horizontal[column];
                var a = top + x.First;
                var b = top + x.Second;
                var c = bottom + x.First;
                var d = bottom + x.Second;
                output[column] = Interpolate(a[0], b[0], c[0], d[0], x.Weight, y.Weight)
                                 | (Interpolate(a[1], b[1], c[1], d[1], x.Weight, y.Weight) << 8)
                                 | (Interpolate(a[2], b[2], c[2], d[2], x.Weight, y.Weight) << 16) | 0xff000000;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Interpolate(byte a, byte b, byte c, byte d, float x, float y)
    {
        var top = a + (b - a) * x;
        var bottom = c + (d - c) * x;
        return (uint)(top + (bottom - top) * y + 0.5f);
    }

    private static void MakeOpaque(Span<byte> pixels)
    {
        for (var index = 3; index < pixels.Length; index += 4) pixels[index] = 255;
    }

    private static unsafe void FlipAndMakeOpaque(Span<byte> pixels, int width, int height, int stride)
    {
        fixed (byte* pointer = pixels)
        {
            for (var row = 0; row < (height + 1) / 2; row++)
            {
                var top = (uint*)(pointer + row * stride);
                var bottom = (uint*)(pointer + (height - row - 1) * stride);
                for (var column = 0; column < width; column++)
                {
                    var saved = top[column];
                    top[column] = bottom[column] | 0xff000000;
                    bottom[column] = saved | 0xff000000;
                }
            }
        }
    }

    private readonly record struct Sample(int First, int Second, float Weight);
}
