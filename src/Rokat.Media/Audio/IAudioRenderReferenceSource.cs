using Rokat.Media.Frames;

namespace Rokat.Media.Audio;

/// <summary>Reads a bounded copy of the actual mixed output after gain and deafen processing.</summary>
public interface IAudioRenderReferenceSource
{
    /// <summary>Changes whenever the output stream is reopened, including a switch that restarts the previous device.</summary>
    int OutputRouteVersion => 0;

    /// <summary>Enables copying only while a prepared processor consumes the reference; other adapters may discard at their consumer.</summary>
    void SetReferenceEnabled(bool enabled)
    {
    }

    IAsyncEnumerable<AudioFrame> ReadRenderedAudioAsync(CancellationToken cancellationToken = default);
    Task SwitchOutputDeviceAsync(string? outputDeviceId, CancellationToken cancellationToken = default);
}
