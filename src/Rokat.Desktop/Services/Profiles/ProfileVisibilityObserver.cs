using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Rokat.Desktop.Services.Profiles;

/// <summary>Observes ancestor visibility only while a profile visual is attached, including panels hidden without detaching their children.</summary>
internal sealed class ProfileVisibilityObserver
{
    private readonly Control _owner;
    private readonly Action _changed;
    private Visual[] _ancestors = [];
    private long _generation;

    public ProfileVisibilityObserver(Control owner, Action changed)
    {
        _owner = owner;
        _changed = changed;
        owner.AttachedToVisualTree += OnAttached;
        owner.DetachedFromVisualTree += OnDetached;
    }

    private void OnAttached(object? sender, VisualTreeAttachmentEventArgs args)
    {
        StopObserving();
        _ancestors = [_owner, .. _owner.GetVisualAncestors()];
        foreach (var visual in _ancestors) visual.PropertyChanged += OnAncestorChanged;
        _changed();
    }

    private void OnDetached(object? sender, VisualTreeAttachmentEventArgs args)
    {
        StopObserving();
        _changed();
    }

    private void OnAncestorChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property != Visual.IsVisibleProperty) return;
        var generation = _generation;
        // Effective visibility propagates after the ancestor's own property notification.
        Dispatcher.UIThread.Post(() =>
        {
            if (generation == _generation) _changed();
        }, DispatcherPriority.Loaded);
    }

    private void StopObserving()
    {
        _generation++;
        foreach (var visual in _ancestors) visual.PropertyChanged -= OnAncestorChanged;
        _ancestors = [];
    }
}
