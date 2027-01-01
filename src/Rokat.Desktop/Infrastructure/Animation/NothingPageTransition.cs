using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Rokat.Desktop.Infrastructure.Animation;

/// <summary>Slides and fades task pages with cancellable input ownership and immediate reduced-motion settlement.</summary>
public sealed class NothingPageTransition : IPageTransition
{
    public bool Reverse { get; set; }
    private long _revision;

    public async Task Start(Visual? from, Visual? to, bool forward, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || ReferenceEquals(from, to)) return;
        var outgoing = from as Control;
        var incoming = to as Control;
        var revision = ++_revision;
        var direction = forward != Reverse ? 1 : -1;
        using var noInput = outgoing is null ? null : new UiMotionInputBlock(outgoing);
        await using var cancellation = cancellationToken.Register(() =>
        {
            if (Dispatcher.UIThread.CheckAccess()) Stop();
            else Dispatcher.UIThread.Post(Stop);
            return;

            void Stop()
            {
                if (revision != _revision) return;
                if (outgoing is not null) UiMotion.Stop(outgoing);
                if (incoming is not null) UiMotion.Stop(incoming);
            }
        });
        if (cancellationToken.IsCancellationRequested) return;
        incoming?.IsVisible = true;
        try
        {
            await Task.WhenAll(
                outgoing is null
                    ? Task.CompletedTask
                    : UiMotion.Animate(outgoing, outgoing.Opacity,
                        outgoing.RenderTransform, 0, UiMotion.Transform(x: -12 * direction), UiMotion.ExitDuration),
                incoming is null
                    ? Task.CompletedTask
                    : UiMotion.RevealAsync(incoming,
                        direction > 0 ? MotionEffect.Right : MotionEffect.Left));
        }
        finally
        {
            if (revision == _revision && !cancellationToken.IsCancellationRequested && outgoing is not null &&
                !ReferenceEquals(from, to)) outgoing.IsVisible = false;
        }
    }
}
