namespace Rokat.Media.Video;

/// <summary>Chooses a screen publication target for sustained motion, before server and network limits.</summary>
public static class ScreenStreamBitratePolicy
{
    private readonly record struct Rates(int At15, int At30, int At60);
    private readonly record struct Profile(int Pixels, Rates Av1, Rates H264, Rates Libaom, Rates OpenH264, Rates H264Amf);

    // Targets in kbit/s at 15, 30 and 60 fps. Use the fitted capture area so that
    // cropping a window or rotating a display does not jump to the next preset.
    private static readonly Profile[] Profiles =
    [
        new(854 * 480, new Rates(650, 1100, 1600), new Rates(1000, 1500, 2000),
            new Rates(900, 2000, 3000), new Rates(900, 2700, 5200), new Rates(1000, 1700, 2600)),
        new(1280 * 720, new Rates(1000, 1600, 2200), new Rates(1600, 2600, 3600),
            new Rates(1600, 3000, 4500), new Rates(2000, 3700, 7500), new Rates(1800, 3000, 4800)),
        new(1920 * 1080, new Rates(1500, 2400, 3600), new Rates(2800, 4200, 6200),
            new Rates(4000, 5000, 8000), new Rates(4000, 5300, 10500), new Rates(3500, 5000, 8000)),
        new(2560 * 1440, new Rates(2500, 3500, 5500), new Rates(4200, 6000, 9000),
            new Rates(6500, 10000, 11000), new Rates(5000, 9500, 13500), new Rates(6500, 8500, 12500)),
        new(3840 * 2160, new Rates(4000, 6000, 10000), new Rates(9500, 14000, 18000),
            new Rates(9500, 14000, 23000), new Rates(7500, 17000, 23000), new Rates(10500, 16000, 20000))
    ];

    /// <summary>Pass the available hardware encoders, or default when processing is forced to CPU.</summary>
    public static int GetAutoKbps(int width, int height, int fps, MediaVideoCodec codec,
        ScreenEncoderCapabilities encoders)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fps);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fps, 60);
        if (codec is not (MediaVideoCodec.Av1 or MediaVideoCodec.H264))
            throw new ArgumentOutOfRangeException(nameof(codec));

        var pixels = (long)width * height;
        var previous = Profiles[0];
        foreach (var profile in Profiles)
        {
            if (pixels <= profile.Pixels)
            {
                if (pixels <= previous.Pixels) return AtFrameRate(previous);
                var weight = (double)(pixels - previous.Pixels) / (profile.Pixels - previous.Pixels);
                return (int)Math.Round(double.Lerp(AtFrameRate(previous), AtFrameRate(profile), weight));
            }
            previous = profile;
        }
        return AtFrameRate(previous);

        int AtFrameRate(Profile profile)
        {
            var rates = codec switch
            {
                MediaVideoCodec.Av1 => encoders.Av1Hardware ? profile.Av1 : profile.Libaom,
                _ when !encoders.H264Hardware => profile.OpenH264,
                _ when encoders.H264Amf => profile.H264Amf,
                _ => profile.H264
            };
            if (fps <= 15) return rates.At15;
            return (int)Math.Round(fps <= 30
                ? double.Lerp(rates.At15, rates.At30, (fps - 15) / 15d)
                : double.Lerp(rates.At30, rates.At60, (fps - 30) / 30d));
        }
    }
}
