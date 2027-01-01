namespace Rokat.GameActivity.Overlay;

/// <summary>Controls a separate, input-transparent overlay without introducing native window APIs into the client.</summary>
public interface IGameOverlayPlatform : IDisposable
{
    /// <summary>Reports a new foreground generation on the platform observer thread.</summary>
    event Action<long>? ForegroundChanged;

    GameOverlayTarget? GetForegroundTarget();
    bool Attach(nint overlayHandle);
    bool Present(GameOverlayTarget target, GameOverlayBounds bounds);
    void Hide();
}

/// <summary>Describes physical screen coordinates; persisted overlay offsets are kept separately in device-independent units.</summary>
public sealed record GameOverlayBounds(int Left, int Top, int Width, int Height);

/// <summary>Identifies a visible foreground window and the current physical extent of its client area.</summary>
public sealed record GameOverlayTarget(
    nint WindowHandle,
    int ProcessId,
    uint ThreadId,
    long ForegroundVersion,
    GameOverlayBounds ClientBounds,
    double Scale);
