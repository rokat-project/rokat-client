namespace Rokat.Media.Capture;

/// <summary>Identifies a capture route that can no longer safely exclude conversation playback.</summary>
public sealed class ScreenAudioRouteUnsafeException(Exception innerException)
    : InvalidOperationException("The screen audio route is no longer safe.", innerException);
