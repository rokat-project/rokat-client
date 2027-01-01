using System.Buffers;
using Rokat.Media.Frames;
using SkiaSharp;

namespace Rokat.Media.Capture;

/// <summary>Fits packed video pixels inside a capture profile with pooled memory and synchronous Skia sampling on a media worker.</summary>
public static class VideoFrameScaler
{
    /// <summary>Returns the original borrowed frame when it fits, otherwise a new owned frame with the same timestamp.</summary>
    public static VideoFrame FitWithin(VideoFrame frame, int maximumWidth, int maximumHeight)
    {
        return FitWithin(frame, maximumWidth, maximumHeight, MemoryPool<byte>.Shared);
    }

    /// <summary>Fits a frame using the caller's pixel pool, whose lifetime may end before retained frame leases.</summary>
    private static VideoFrame FitWithin(VideoFrame frame, int maximumWidth, int maximumHeight, MemoryPool<byte> pixels)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumHeight, 1);
        ValidatePixels(frame.Width, frame.Height, frame.Stride, frame.Format, frame.Pixels.Length);
        if (frame.Width <= maximumWidth && frame.Height <= maximumHeight) return frame;

        var (width, height) = FitSize(frame.Width, frame.Height, maximumWidth, maximumHeight);
        var stride = checked(width * 4);
        var length = checked(stride * height);
        var owner = pixels.Rent(length);
        try
        {
            Scale(frame, owner.Memory[..length], width, height, stride);
            return new VideoFrame(owner, length, width, height, stride, frame.Format, frame.Timestamp,
                frame.CaptureCadenceFps);
        }
        catch
        {
            owner.Dispose();
            throw;
        }
    }

    /// <summary>Copies or downsamples borrowed pixels into one owned frame before the source memory becomes unavailable.</summary>
    public static VideoFrame CopyWithin(ReadOnlySpan<byte> source, int sourceWidth, int sourceHeight, int sourceStride,
        VideoPixelFormat format, TimeSpan timestamp, int maximumWidth, int maximumHeight, MemoryPool<byte> pixels)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumHeight, 1);
        ValidatePixels(sourceWidth, sourceHeight, sourceStride, format, source.Length);

        var (width, height) = FitSize(sourceWidth, sourceHeight, maximumWidth, maximumHeight);
        var stride = checked(width * 4);
        var length = checked(stride * height);
        var owner = pixels.Rent(length);
        try
        {
            var destination = owner.Memory.Span[..length];
            if (width == sourceWidth && height == sourceHeight)
            {
                if (sourceStride == stride) source[..length].CopyTo(destination);
                else
                    for (var row = 0; row < height; row++)
                        source.Slice(row * sourceStride, stride).CopyTo(destination.Slice(row * stride, stride));
            }
            else
            {
                Scale(source, sourceWidth, sourceHeight, sourceStride, format, destination, width, height, stride);
            }

            return new VideoFrame(owner, length, width, height, stride, format, timestamp);
        }
        catch
        {
            owner.Dispose();
            throw;
        }
    }

    /// <summary>Computes the shared aspect-preserving capture dimensions without upscaling or stretching encoder pixels.</summary>
    public static (int Width, int Height) FitSize(int sourceWidth, int sourceHeight, int maximumWidth,
        int maximumHeight)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceHeight, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumHeight, 1);
        if (sourceWidth <= maximumWidth && sourceHeight <= maximumHeight) return (sourceWidth, sourceHeight);
        var scale = Math.Min((double)maximumWidth / sourceWidth, (double)maximumHeight / sourceHeight);
        var width = Math.Max(1, (int)Math.Floor(sourceWidth * scale));
        var height = Math.Max(1, (int)Math.Floor(sourceHeight * scale));
        // Keep ordinary encoder dimensions even without stretching the source aspect ratio.
        if (width > 1) width &= ~1;
        if (height > 1) height &= ~1;
        return (width, height);
    }

    private static void ValidatePixels(int width, int height, int stride, VideoPixelFormat format, int byteCount)
    {
        try
        {
            PackedVideoFrameGeometry.Validate(width, height, stride, format, byteCount);
        }
        catch (Exception error) when (error is ArgumentException or OverflowException)
        {
            // The scaler previously compared widened products with the available memory.
            // An extent beyond Int32 remains invalid input here, rather than an arithmetic failure.
            throw new InvalidDataException("Capture pixels do not match the source dimensions or format.");
        }
    }

    private static void Scale(VideoFrame frame, Memory<byte> destination, int width, int height, int stride)
    {
        Scale(frame.Pixels.Span, frame.Width, frame.Height, frame.Stride, frame.Format,
            destination.Span, width, height, stride);
    }

    private static void Scale(ReadOnlySpan<byte> pixels, int sourceWidth, int sourceHeight, int rowStride,
        VideoPixelFormat format, Span<byte> destination, int width, int height, int stride)
    {
        var color = format == VideoPixelFormat.Bgra32 ? SKColorType.Bgra8888 : SKColorType.Rgba8888;
        // Skia requires rowBytes divisible by the pixel size. Preserve arbitrary
        // valid capture padding by compacting only such inputs into pooled rows.
        var packedStride = checked(sourceWidth * 4);
        using var aligned = rowStride % 4 == 0
            ? null
            : MemoryPool<byte>.Shared.Rent(checked(packedStride * sourceHeight));
        var sourcePixels =
            aligned is null ? pixels : aligned.Memory.Span[..checked(packedStride * sourceHeight)];
        var sourceStride = aligned is null ? rowStride : packedStride;
        if (aligned is not null)
            for (var row = 0; row < sourceHeight; row++)
                pixels.Slice(row * rowStride, packedStride)
                    .CopyTo(aligned.Memory.Span.Slice(row * packedStride, packedStride));

        // The frame contract interpolates all four stored channels independently.
        // Identical Premul tags select that bytewise path without an implicit
        // premultiply/unpremultiply round-trip; no color spaces are attached.
        ScalePacked32(sourcePixels, sourceWidth, sourceHeight, sourceStride, destination, width, height, stride,
            color, SKAlphaType.Premul, "Video pixel scaling failed.");
    }

    /// <summary>Scales borrowed packed pixels synchronously with explicit color and alpha semantics.</summary>
    internal static unsafe void ScalePacked32(ReadOnlySpan<byte> source, int sourceWidth, int sourceHeight,
        int sourceStride, Span<byte> destination, int width, int height, int stride, SKColorType color,
        SKAlphaType alpha, string errorMessage)
    {
        // Pointers and pixmaps never outlive this call or own the application's buffers.
        // Callers supply a source stride divisible by the four-byte pixel size.
        fixed (byte* sourcePointer = source)
        fixed (byte* destinationPointer = destination)
        {
            var sourceAddress = (nint)sourcePointer;
            var targetAddress = (nint)destinationPointer;
            var groups = GreatestCommonDivisor(sourceHeight, height);
            var workers = WorkerCount(width, height, groups);
            if (workers == 1)
            {
                ScalePixels(sourceAddress, sourceWidth, sourceHeight, sourceStride, targetAddress, width, height,
                    stride, color, alpha, errorMessage);
                return;
            }

            // Integer-aligned stripes have exactly the full image's sampling grid.
            // Downsampling never reads across their edges. Bound native concurrency
            // and reserve at least half the CPUs for voice/encoding; no per-pixel math.
            Parallel.For(0, workers, new ParallelOptions { MaxDegreeOfParallelism = workers }, worker =>
            {
                var first = (int)((long)worker * groups / workers);
                var last = (int)((long)(worker + 1) * groups / workers);
                var sourceRow = first * (sourceHeight / groups);
                var targetRow = first * (height / groups);
                ScalePixels(sourceAddress + sourceRow * sourceStride, sourceWidth,
                    (last - first) * (sourceHeight / groups), sourceStride,
                    targetAddress + targetRow * stride, width, (last - first) * (height / groups), stride, color,
                    alpha, errorMessage);
            });
        }
    }

    private static void ScalePixels(nint sourceAddress, int sourceWidth, int sourceHeight, int sourceStride,
        nint targetAddress, int width, int height, int stride, SKColorType color, SKAlphaType alpha,
        string errorMessage)
    {
        using var source = new SKPixmap(new SKImageInfo(sourceWidth, sourceHeight, color, alpha),
            sourceAddress, sourceStride);
        using var target = new SKPixmap(new SKImageInfo(width, height, color, alpha), targetAddress,
            stride);
        if (!source.ScalePixels(target, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None)))
            throw new InvalidOperationException(errorMessage);
    }

    internal static int WorkerCount(int width, int height, int groups)
    {
        return (long)width * height >= 400_000
            ? Math.Min(groups, Math.Min(8, Math.Max(1, Environment.ProcessorCount / 2)))
            : 1;
    }

    private static int GreatestCommonDivisor(int left, int right)
    {
        while (right != 0) (left, right) = (right, left % right);
        return left;
    }
}
