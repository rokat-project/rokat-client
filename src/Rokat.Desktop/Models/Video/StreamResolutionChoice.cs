using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Video;

/// <summary>A saved resolution preference and its actual output for the selected source.</summary>
public sealed record StreamResolutionChoice(int Height, int Width = 0, int OutputHeight = 0)
{
    public bool IsOriginalSize { get; init; }

    public TextValue CompactName => Width > 0 && (Height == 0 || OutputHeight != Height)
        ? DimensionsHint
        : Height > 0 ? $"{Height}p" : TextValue.Resource("VideoSourceQuality");

    public TextValue Name => IsOriginalSize
        ? TextValue.Resource("ScreenQualityOriginalResolution", Width, OutputHeight)
        : CompactName;

    public TextValue DimensionsHint => Width > 0
        ? TextValue.Raw("{0} × {1}", Width, OutputHeight)
        : Height > 0 ? $"{Height}p" : TextValue.Resource("VideoSourceQuality");

    public bool HasDetail => IsOriginalSize || Width > 0 && Height > 0 && OutputHeight == Height;
    public TextValue Detail => IsOriginalSize ? TextValue.Resource("ScreenQualityOriginalSize") : DimensionsHint;
}
