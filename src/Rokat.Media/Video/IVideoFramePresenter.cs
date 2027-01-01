using Rokat.Media.Frames;

namespace Rokat.Media.Video;

/// <summary>Presents a borrowed video frame through a bounded platform surface without owning capture or SDK objects.</summary>
public interface IVideoFramePresenter : IAsyncDisposable
{
    Task PresentAsync(VideoFrame frame, CancellationToken cancellationToken);
    Task ClearAsync(CancellationToken cancellationToken = default);
}
