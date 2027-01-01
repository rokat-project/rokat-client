using Rokat.Media;
using Rokat.Media.Capture;
using Rokat.Media.Video;

namespace Rokat.Desktop.Services.Preferences;

/// <summary>Fits screen capture without upscaling and caps automatic and manual rates at the server limit.</summary>
internal static class ScreenStreamSettingsPolicy
{
    public static IReadOnlyList<int> ResolutionHeights { get; } = [480, 720, 1080, 1440, 2160];

    public static IReadOnlyList<int> ManualBitratesKbps { get; } =
        [500, 1000, 1500, 2000, 2500, 3000, 4000, 6000, 8000, 10000, 12000, 16000, 20000, 25000];

    public static bool ResolutionFits(int height, ScreenShareQualityDto ceiling, ScreenCaptureSourceInfo? source)
    {
        return height <= ceiling.Height && WidthForHeight(height) <= ceiling.Width &&
               (source is null || height <= source.Height || WidthForHeight(height) <= source.Width);
    }

    public static ScreenShareQualityDto CreateQuality(int sourceWidth, int sourceHeight, int resolutionHeight, int fps,
        int manualBitrateKbps, ScreenSharePreset maximum, MediaVideoCodec codec, ScreenEncoderCapabilities encoders)
    {
        var ceiling = MediaQualityPolicy.GetPreset(maximum).Quality;
        var (width, height) = FitDimensions(sourceWidth, sourceHeight, resolutionHeight, ceiling);
        fps = Math.Min(fps, ceiling.FramesPerSecond);
        var bitrate = manualBitrateKbps == 0
            ? ScreenStreamBitratePolicy.GetAutoKbps(width, height, fps, codec, encoders)
            : manualBitrateKbps;
        return new ScreenShareQualityDto(width, height, fps, Math.Min(bitrate, ceiling.BitrateKbps));
    }

    /// <summary>Uses the same fitted pixel dimensions for the selectable resolutions and the actual request.</summary>
    internal static (int Width, int Height) FitDimensions(int sourceWidth, int sourceHeight, int resolutionHeight,
        ScreenShareQualityDto ceiling)
    {
        var width = resolutionHeight == 0 ? ceiling.Width : Math.Min(ceiling.Width, WidthForHeight(resolutionHeight));
        var height = resolutionHeight == 0 ? ceiling.Height : Math.Min(ceiling.Height, resolutionHeight);
        var scale = Math.Min(1d, Math.Min((double)width / sourceWidth, (double)height / sourceHeight));
        return (EvenDimension(sourceWidth * scale), EvenDimension(sourceHeight * scale));
    }

    private static int WidthForHeight(int height)
    {
        return height == 480 ? 854 : height * 16 / 9;
    }

    private static int EvenDimension(double value)
    {
        return Math.Max(2, (int)Math.Floor(value) & ~1);
    }
}
