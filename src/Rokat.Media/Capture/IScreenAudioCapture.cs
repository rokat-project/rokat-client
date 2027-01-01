namespace Rokat.Media.Capture;

/// <summary>Enumerates explicit screen sound choices and rejects routes that would recapture conversation playback.</summary>
public interface IScreenAudioCapture : ISystemAudioCapture, ISystemAudioCapabilityProvider
{
    Task<IReadOnlyList<CaptureSource>> GetSourcesForScreenAsync(string? screenSourceId, string? conversationOutputId,
        CancellationToken cancellationToken = default);

    Task ValidateRouteAsync(string audioSourceId, string? conversationOutputId,
        CancellationToken cancellationToken = default);
}
