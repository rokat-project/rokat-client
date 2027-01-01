using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Rokat.Desktop.Services.Images;

/// <summary>Tracks media visibility from viewport changes without repeating ancestor geometry scans on every layout.</summary>
internal sealed class ImageViewportObserver : IDisposable
{
    private readonly Control _control;
    private readonly Action<bool> _changed;
    private readonly bool _includeEmptyHeight;
    private readonly Visual[] _ancestors;
    private readonly TopLevel? _topLevel;
    private Rect? _effectiveViewport;
    private bool? _visible;
    private bool _refreshQueued, _disposed;

    public ImageViewportObserver(Control control, Action<bool> changed, bool includeEmptyHeight = false)
    {
        _control = control;
        _changed = changed;
        _includeEmptyHeight = includeEmptyHeight;
        _ancestors = [.. control.GetVisualAncestors()];
        _topLevel = TopLevel.GetTopLevel(control);
        control.EffectiveViewportChanged += OnViewportChanged;
        control.PropertyChanged += OnPropertyChanged;
        foreach (var ancestor in _ancestors) ancestor.PropertyChanged += OnPropertyChanged;
        Refresh();
        QueueRefresh();
    }

    private void OnViewportChanged(object? sender, Avalonia.Layout.EffectiveViewportChangedEventArgs args)
    {
        _effectiveViewport = args.EffectiveViewport;
        QueueRefresh();
    }

    private void QueueRefresh()
    {
        if (_disposed || _refreshQueued) return;
        _refreshQueued = true;
        // Virtualized rows can pass through several temporary origins in one layout.
        // Observe the completed frame once instead of cancelling a read at each origin.
        Dispatcher.UIThread.Post(() =>
        {
            _refreshQueued = false;
            if (!_disposed) Refresh();
        }, DispatcherPriority.Loaded);
    }

    private void OnPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == Visual.OpacityProperty)
        {
            // Fades only change visibility when crossing zero, not on every animation frame.
            var wasVisible = args.GetOldValue<double>() > 0;
            var isVisible = args.GetNewValue<double>() > 0;
            if (wasVisible != isVisible) QueueRefresh();
        }
        else if (args.Property == Visual.ClipToBoundsProperty)
        {
            // Changing a render clip does not necessarily schedule a layout pass.
            _effectiveViewport = null;
            QueueRefresh();
        }
        else if (args.Property == Visual.IsVisibleProperty || args.Property == Window.WindowStateProperty ||
                 (ReferenceEquals(sender, _control) && args.Property == Visual.BoundsProperty))
        {
            QueueRefresh();
        }
    }

    private void Refresh()
    {
        if (_disposed) return;
        var visible = IsVisible();
        if (_visible == visible) return;
        _visible = visible;
        _changed(visible);
    }

    private bool IsVisible()
    {
        if (!_control.IsEffectivelyVisible || _control.Opacity <= 0 || _control.Bounds.Width <= 0 ||
            (!_includeEmptyHeight && _control.Bounds.Height <= 0) || _topLevel is not { IsVisible: true } ||
            _topLevel is Window { WindowState: WindowState.Minimized }) return false;
        if (_ancestors.Any(ancestor => !ancestor.IsVisible || ancestor.Opacity <= 0))
            return false;

        var empty = _control.Bounds.Height == 0;
        var bounds = new Rect(_control.Bounds.Size);
        // An empty list and its scroll presenter can both collapse before an adorner reserves height.
        if (empty)
            bounds = bounds.WithHeight(1);
        else if (_effectiveViewport is { } viewport)
            return viewport is { Width: > 0, Height: > 0 } && bounds.Intersects(viewport);

        // An observer can be added to already arranged content without another layout pass.
        // Until Avalonia supplies its first viewport, take a one-off geometry snapshot.
        foreach (var ancestor in _ancestors)
        {
            if (!ancestor.ClipToBounds && ancestor is not TopLevel && ancestor is not ScrollViewer) continue;
            if (ancestor.TranslatePoint(default, _control) is not { } origin) return false;
            var clip = new Rect(origin, ancestor.Bounds.Size);
            if (empty && clip.Height == 0) clip = clip.WithHeight(1);
            bounds = bounds.Intersect(clip);
            if (bounds.Width <= 0 || bounds.Height <= 0) return false;
        }

        return true;
    }

    public void Dispose()
    {
        _disposed = true;
        _control.EffectiveViewportChanged -= OnViewportChanged;
        _control.PropertyChanged -= OnPropertyChanged;
        foreach (var ancestor in _ancestors) ancestor.PropertyChanged -= OnPropertyChanged;
    }
}
