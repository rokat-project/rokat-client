using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Rokat.Desktop.Models.Video;

namespace Rokat.Desktop.Controls.Video;

/// <summary>Requests local preview frames only while its source card intersects the visible picker viewport.</summary>
public sealed class CaptureSourcePreviewCard : Button
{
    protected override Type StyleKeyOverride => typeof(Button);
    private PublishSourceChoice? _source;
    private bool _attached;
    private Rect _viewport;

    public CaptureSourcePreviewCard()
    {
        EffectiveViewportChanged += OnViewportChanged;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DataContextProperty)
        {
            _source?.PreviewVisible = false;
            _source = DataContext as PublishSourceChoice;
        }

        UpdateVisibility();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        UpdateVisibility();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        UpdateVisibility();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnViewportChanged(object? sender, EffectiveViewportChangedEventArgs args)
    {
        _viewport = args.EffectiveViewport;
        UpdateVisibility();
    }

    private void UpdateVisibility()
    {
        if (_source is null) return;
        _source.PreviewVisible = _attached && IsEffectivelyVisible && _viewport.Intersects(new Rect(Bounds.Size));
        Classes.Set("selectedSource", _source.IsSelected);
    }
}
