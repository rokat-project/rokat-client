using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Rokat.Desktop.Services.Images;

public delegate Task<ImagePreview.Lease> AttachmentImageReader(FileAttachmentDto attachment, bool preview,
    CancellationToken cancellationToken, AttachmentPreviewSize? size = null);

/// <summary>Describes the screen pixels a preview must cover while preserving the source aspect ratio.</summary>
public readonly record struct AttachmentPreviewSize(PixelSize Viewport, bool Fill = false)
{
    public static AttachmentPreviewSize? From(Control surface, bool fill = false)
    {
        if (surface.Bounds.Size is not { Width: > 0, Height: > 0 } size ||
            TopLevel.GetTopLevel(surface) is not { } top || surface.TransformToVisual(top) is not { } transform)
            return null;

        var bounds = new Rect(size).TransformToAABB(transform).Size;
        return new AttachmentPreviewSize(new PixelSize(RoundPixels(bounds.Width * top.RenderScaling),
            RoundPixels(bounds.Height * top.RenderScaling)), fill);
    }

    internal PixelSize Fit(PixelSize source)
    {
        if (Viewport.Width <= 0 || Viewport.Height <= 0) return source;
        var width = (double)Viewport.Width / source.Width;
        var height = (double)Viewport.Height / source.Height;
        var scale = Math.Min(1, Fill ? Math.Max(width, height) : Math.Min(width, height));
        return new PixelSize(Math.Max(1, (int)Math.Ceiling(source.Width * scale)),
            Math.Max(1, (int)Math.Ceiling(source.Height * scale)));
    }

    // Round up slightly so a live window resize doesn't create a variant for every pixel.
    private static int RoundPixels(double pixels)
    {
        return 16 * (int)Math.Ceiling(Math.Clamp(pixels, 1, FilePreviewLimits.DirectAnimationWidth) / 16);
    }
}

/// <summary>Coalesces changes to a laid-out preview surface and its monitor or window scale.</summary>
internal sealed class AttachmentPreviewViewport : IDisposable
{
    private readonly Control _surface;
    private readonly TopLevel? _top;
    private readonly Transform? _layoutScale;
    private readonly DispatcherTimer _settled = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private readonly Action _changed;

    public AttachmentPreviewViewport(Control surface, Action changed)
    {
        _surface = surface;
        _changed = changed;
        _top = TopLevel.GetTopLevel(surface);
        _layoutScale = surface.GetVisualAncestors().OfType<LayoutTransformControl>().FirstOrDefault()
            ?.LayoutTransform as Transform;
        _surface.SizeChanged += OnChanged;
        if (_top is not null) _top.ScalingChanged += OnChanged;
        if (_layoutScale is not null) _layoutScale.Changed += OnChanged;
        _settled.Tick += OnSettled;
    }

    private void OnChanged(object? sender, EventArgs args)
    {
        _settled.Stop();
        _settled.Start();
    }

    private void OnSettled(object? sender, EventArgs args)
    {
        _settled.Stop();
        _changed();
    }

    public void Dispose()
    {
        _settled.Stop();
        _settled.Tick -= OnSettled;
        _surface.SizeChanged -= OnChanged;
        if (_top is not null) _top.ScalingChanged -= OnChanged;
        if (_layoutScale is not null) _layoutScale.Changed -= OnChanged;
    }
}
