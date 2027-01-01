namespace Rokat.Desktop.Models.Video;

public sealed record StreamFrameRateChoice(int FramesPerSecond)
{
    public string Name => $"{FramesPerSecond} FPS";
}
