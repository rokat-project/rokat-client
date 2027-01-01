namespace Rokat.Media.Frames;

/// <summary>Checks packed BGRA/RGBA row and buffer extents independently of capture or publication dimension limits.</summary>
public static class PackedVideoFrameGeometry
{
    public static void Validate(int width, int height, int stride, VideoPixelFormat format, int byteCount)
    {
        if (width < 1 || height < 1)
            throw new ArgumentException("Video frame dimensions must be positive.");

        var packedStride = format switch
        {
            VideoPixelFormat.Bgra32 or VideoPixelFormat.Rgba32 => checked(width * 4),
            _ => throw new ArgumentException("Video publication accepts BGRA32 or RGBA32 pixels.")
        };
        if (stride < packedStride)
            throw new ArgumentException("Video frame stride is smaller than its packed row size.");

        var requiredBytes = checked(stride * height);
        if (byteCount < requiredBytes)
            throw new ArgumentException("Video frame pixel memory is smaller than stride × height.");
    }
}
