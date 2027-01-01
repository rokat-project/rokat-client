using Rokat.Media.Frames;

namespace Rokat.Media.Video;

/// <summary>Lets one room publication sample captured pixels before the video queue, encoder and RTP pacer.</summary>
internal sealed class ScreenPublicationFrames(Func<Action<VideoFrame>?, IAsyncEnumerable<VideoFrame>> capture)
    : IAsyncEnumerable<VideoFrame>
{
    public IAsyncEnumerable<VideoFrame> WithPreview(Action<VideoFrame> sample) => capture(sample);

    public IAsyncEnumerator<VideoFrame> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
        capture(null).GetAsyncEnumerator(cancellationToken);
}
