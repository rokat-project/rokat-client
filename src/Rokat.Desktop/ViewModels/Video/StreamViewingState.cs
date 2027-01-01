using Rokat.Desktop.Models.Video;

namespace Rokat.Desktop.ViewModels.Video;

/// <summary>Keeps the selected stream and its window placement for the duration of a viewing session.</summary>
internal sealed class StreamViewingState(RemoteStreamTileViewModel stream)
{
    public RemoteStreamTileViewModel Stream { get; set; } = stream;
    public bool HasPresentedFrame { get; set; }
    public bool IsRecovering { get; set; }
    public bool IsEnded { get; set; }
    public StreamViewerPlacement Placement { get; set; }
    public StreamViewerPlacement ReturnPlacement { get; set; }
}
