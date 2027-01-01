using Avalonia;
using Avalonia.Controls;
using Rokat.Desktop.Infrastructure.Animation;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Aligns a virtualized conversation with its measured last row and animates outgoing appends.</summary>
internal sealed class ChatTail(ListBox list, Action queuePosition)
{
    private long _revision;
    private TimeSpan? _started;
    private double _progress;

    public bool IsAnimating { get; private set; }

    public static double MaxOffset(ScrollViewer viewport) =>
        Math.Max(0, viewport.Extent.Height - viewport.Viewport.Height);

    public bool IsNearEnd(ScrollViewer viewport) =>
        TryGetBottom(viewport, out var bottom) &&
        bottom <= viewport.Viewport.Height + Math.Max(28, viewport.Viewport.Height * .03);

    private bool TryGetBottom(ScrollViewer viewport, out double bottom)
    {
        bottom = 0;
        if (list.Items.Count == 0 || list.ContainerFromIndex(list.Items.Count - 1) is not
                { IsMeasureValid: true, IsArrangeValid: true, Bounds.Height: > 0 } row ||
            row.TranslatePoint(default, viewport) is not { } point) return false;
        bottom = point.Y + row.Bounds.Height + list.Padding.Bottom;
        return double.IsFinite(bottom);
    }

    public bool Align(ScrollViewer viewport)
    {
        if (list.Items.Count == 0 || !double.IsFinite(viewport.Viewport.Height) || viewport.Viewport.Height <= 0)
            return true;
        if (!TryGetBottom(viewport, out var bottom)) return false;
        // The extent estimates unrealized rows. Keep the actual last row in place as those estimates change.
        var offset = Math.Clamp(viewport.Offset.Y + bottom - viewport.Viewport.Height, 0, MaxOffset(viewport));
        if (Math.Abs(viewport.Offset.Y - offset) > 0.5)
            viewport.Offset = new Vector(viewport.Offset.X, offset);
        return true;
    }

    public void RealizeAppendedTail(Window window, ScrollViewer viewport)
    {
        if (list.Items.Count < 2 || list.ContainerFromIndex(list.Items.Count - 1) is not null ||
            list.ContainerFromIndex(list.Items.Count - 2) is not { } previous ||
            previous.TranslatePoint(default, viewport) is null || MaxOffset(viewport) - viewport.Offset.Y < 1) return;
        // Avalonia can clip its cached realization viewport to the old panel bounds.
        // Refresh it by a full DIP (layout rounding) and restore the old row before the next frame.
        var offset = viewport.Offset;
        viewport.Offset += new Vector(0, 1);
        window.UpdateLayout();
        viewport.Offset = offset;
        window.UpdateLayout();
    }

    public void Animate(Window window, ScrollViewer viewport)
    {
        if (!IsAnimating) UiMotion.AnimationSettingsChanged += OnMotionChanged;
        IsAnimating = true;
        _started = null;
        _progress = 0;
        var revision = ++_revision;
        window.RequestAnimationFrame(timestamp => Advance(window, viewport, timestamp, revision));
    }

    public void Cancel()
    {
        if (!IsAnimating) return;
        UiMotion.AnimationSettingsChanged -= OnMotionChanged;
        IsAnimating = false;
        _revision++;
    }

    private void OnMotionChanged()
    {
        if (UiMotion.IsEnabled || !IsAnimating) return;
        Cancel();
        if (list.Scroll is ScrollViewer viewport && !Align(viewport)) queuePosition();
    }

    private void Advance(Window window, ScrollViewer viewport, TimeSpan timestamp, long revision)
    {
        if (revision != _revision) return;
        if (!UiMotion.IsEnabled || !window.IsVisible || window.WindowState == WindowState.Minimized ||
            !list.IsEffectivelyVisible || list.Scroll != viewport)
        {
            Cancel();
            if (list.Scroll is ScrollViewer remaining) Align(remaining);
            return;
        }

        // Clearing the editor/reply can resize the viewport before the first rendered frame.
        if (_started is null) window.UpdateLayout();
        if (revision != _revision) return;
        RealizeAppendedTail(window, viewport);
        if (revision != _revision) return;
        if (!TryGetBottom(viewport, out var bottom))
        {
            Cancel();
            queuePosition();
            return;
        }

        var overflow = bottom - viewport.Viewport.Height;
        if (overflow <= .5)
        {
            Cancel();
            Align(viewport);
            return;
        }

        _started ??= timestamp;
        var progress = Math.Clamp((timestamp - _started.Value).TotalMilliseconds /
                                  UiMotion.EnterDuration.TotalMilliseconds, 0, 1);
        var eased = 1 - Math.Pow(1 - progress, 3);
        // Consume a fraction of the remaining distance so a new estimated origin never reverses the motion.
        var finished = progress >= 1 || eased >= 1;
        var fraction = finished ? 1 : Math.Clamp((eased - _progress) / (1 - _progress), 0, 1);
        _progress = eased;
        viewport.Offset = new Vector(viewport.Offset.X,
            Math.Clamp(viewport.Offset.Y + overflow * fraction, 0, MaxOffset(viewport)));
        if (finished)
        {
            Cancel();
            list.InvalidateArrange();
            return;
        }

        window.RequestAnimationFrame(next => Advance(window, viewport, next, revision));
    }
}
