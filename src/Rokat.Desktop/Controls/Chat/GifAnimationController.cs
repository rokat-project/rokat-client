using Avalonia;
using Avalonia.Controls;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Owns a control's cancellable GIF playback request and compositor visual.</summary>
internal sealed class GifAnimationController(
    Control control,
    Func<AnimatedImageSource, CancellationToken, Task<GifPlayback?>>? startPlayback = null)
{
    private readonly Func<AnimatedImageSource, CancellationToken, Task<GifPlayback?>> _startPlayback =
        startPlayback ?? GifPlayback.StartAsync;
    private CancellationTokenSource? _request;
    private GifPlayback? _playback;
    private CompositionCustomVisual? _visual;

    public bool IsActive => _visual is not null;

    public Task Start(AnimatedImageSource source, Func<bool> isCurrent,
        Func<GifPlayback, CompositionCustomVisualHandler> createHandler, Action started)
    {
        if (_request is not null) return Task.CompletedTask;
        var request = _request = new CancellationTokenSource();
        return StartAsync(source, request, isCurrent, createHandler, started);
    }

    public void Update(Size size, object presentation)
    {
        if (_visual is not { } visual) return;
        visual.Size = new System.Numerics.Vector2((float)size.Width, (float)size.Height);
        visual.SendHandlerMessage(presentation);
    }

    public void Stop()
    {
        var request = _request;
        _request = null;
        request?.Cancel();
        request?.Dispose();
        if (_visual is not null)
        {
            _visual.SendHandlerMessage(false);
            ElementComposition.SetElementChildVisual(control, null);
            _visual = null;
        }

        _playback?.Dispose();
        _playback = null;
    }

    private async Task StartAsync(AnimatedImageSource source, CancellationTokenSource request,
        Func<bool> isCurrent, Func<GifPlayback, CompositionCustomVisualHandler> createHandler, Action started)
    {
        GifPlayback? playback = null;
        try
        {
            playback = await _startPlayback(source, request.Token);
            var readyPlayback = playback;
            if (readyPlayback is null) return;

            // Decoding resumes on a worker thread. Serialize the final identity check and visual
            // attachment with Stop so a cancelled request cannot install a stale compositor visual.
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (request.IsCancellationRequested || !IsCurrent(request, isCurrent) ||
                    ElementComposition.GetElementVisual(control)?.Compositor is not { } compositor) return;

                var visual = compositor.CreateCustomVisual(createHandler(readyPlayback));
                ElementComposition.SetElementChildVisual(control, visual);
                _visual = visual;
                _playback = readyPlayback;
                playback = null;
                started();
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Serilog.Log.Debug(exception, "Animation playback could not start; retaining the first frame");
        }
        finally
        {
            playback?.Dispose();
            // A failed or budget-rejected attempt must release the sentinel on the UI thread,
            // allowing a later visibility or property change to make one new attempt.
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_request, request) || _visual is not null) return;
                _request = null;
                request.Dispose();
            });
        }
    }

    private bool IsCurrent(CancellationTokenSource request, Func<bool> isCurrent)
    {
        return ReferenceEquals(_request, request) && isCurrent();
    }
}
