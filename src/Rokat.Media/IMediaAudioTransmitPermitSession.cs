using Rokat.Media.Frames;

namespace Rokat.Media;

/// <summary>Optionally supports rechecking a microphone privacy permit in the media frame queue.</summary>
public interface IMediaAudioTransmitPermitSession
{
    Task<IMediaPublication> PublishAudioWithTransmitPermitAsync(
        MediaTrackSource source,
        string trackName,
        MediaAudioFormat format,
        IAsyncEnumerable<AudioFrame> frames,
        Func<MediaAudioTransmitPermit> transmitPermit,
        CancellationToken cancellationToken = default);
}
