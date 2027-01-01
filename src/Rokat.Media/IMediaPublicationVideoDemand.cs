namespace Rokat.Media;

/// <summary>Reports whether the SFU currently requests frames from a local video publication, independently of captured pixels.</summary>
public interface IMediaPublicationVideoDemand
{
    bool IsVideoRequested { get; }

    /// <summary>Requests one capture sample independently of the continuous video encoder.</summary>
    bool IsScreenPreviewRequested => false;

    /// <summary>Returns capture limits chosen by the encoder independently of the last captured frame size.</summary>
    ScreenCaptureTarget? CaptureTarget { get; }

    event EventHandler? VideoDemandChanged;
}

/// <summary>Limits work before readback. A null size retains the configured preview resolution.</summary>
public sealed record ScreenCaptureTarget(int FramesPerSecond, MediaVideoDisplaySize? Size);
