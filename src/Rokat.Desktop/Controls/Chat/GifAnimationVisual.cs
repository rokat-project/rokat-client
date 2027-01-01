using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Schedules compositor redraws when the animation worker publishes a new frame.</summary>
internal abstract class GifAnimationVisual<TPresentation>(GifPlayback playback) : CompositionCustomVisualHandler
    where TPresentation : class
{
    private TPresentation? _presentation;
    private bool _stopped;
    private long _version = -1;

    public sealed override void OnMessage(object message)
    {
        switch (message)
        {
            case false:
                {
                    _stopped = true;
                }
                break;
            case TPresentation presentation:
                {
                    _presentation = presentation;
                    Invalidate();
                    RegisterForNextAnimationFrameUpdate();
                }
                break;
        }
    }

    public sealed override void OnAnimationFrameUpdate()
    {
        if (_stopped) return;
        var version = playback.Version;
        if (version != _version)
        {
            _version = version;
            Invalidate();
        }

        if (playback.IsRunning) RegisterForNextAnimationFrameUpdate();
    }

    public sealed override void OnRender(ImmediateDrawingContext context)
    {
        if (!_stopped && _presentation is { } presentation) DrawFrame(context, playback, presentation);
    }

    protected abstract void DrawFrame(ImmediateDrawingContext context, GifPlayback playback,
        TPresentation presentation);
}
