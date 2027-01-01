using Rokat.Media.Capture;

namespace Rokat.Media.Video;

public sealed record VideoSources(
    IReadOnlyList<CaptureSource> Cameras,
    IReadOnlyList<CaptureSource> Screens,
    IReadOnlyList<CaptureSource> AudioSources);
