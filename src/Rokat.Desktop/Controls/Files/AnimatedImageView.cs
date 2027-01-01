using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Skia;
using Rokat.Desktop.Controls.Chat;
using Rokat.Desktop.Services.Images;
using SkiaSharp;

namespace Rokat.Desktop.Controls.Files;

/// <summary>Plays visible GIF and WebP animations through Avalonia composition within the shared image budget.</summary>
public sealed class AnimatedImageView : Control
{
    public static readonly StyledProperty<IImage?> SourceProperty = Image.SourceProperty.AddOwner<AnimatedImageView>();

    public static readonly StyledProperty<Stretch>
        StretchProperty = Image.StretchProperty.AddOwner<AnimatedImageView>();

    public static readonly StyledProperty<StretchDirection> StretchDirectionProperty =
        Image.StretchDirectionProperty.AddOwner<AnimatedImageView>();

    public static readonly StyledProperty<AnimatedImageSource?> AnimationProperty =
        AvaloniaProperty.Register<AnimatedImageView, AnimatedImageSource?>(nameof(Animation));

    private ImageViewportObserver? _viewport;
    private readonly GifAnimationController _animation;
    private bool _visible;

    public AnimatedImageView()
    {
        _animation = new GifAnimationController(this);
    }

    static AnimatedImageView()
    {
        AffectsMeasure<AnimatedImageView>(SourceProperty, StretchProperty, StretchDirectionProperty);
        AffectsRender<AnimatedImageView>(SourceProperty, StretchProperty, StretchDirectionProperty);
    }

    public IImage? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public Stretch Stretch
    {
        get => GetValue(StretchProperty);
        set => SetValue(StretchProperty, value);
    }

    public StretchDirection StretchDirection
    {
        get => GetValue(StretchDirectionProperty);
        set => SetValue(StretchDirectionProperty, value);
    }

    public AnimatedImageSource? Animation
    {
        get => GetValue(AnimationProperty);
        set => SetValue(AnimationProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        return Source is { } source ? Stretch.CalculateSize(availableSize, source.Size, StretchDirection) : default;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        return Source is { } source ? Stretch.CalculateSize(finalSize, source.Size, StretchDirection) : default;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs args)
    {
        base.OnAttachedToVisualTree(args);
        _viewport = new ImageViewportObserver(this, visible =>
        {
            _visible = visible;
            if (visible) TryStart();
            else Stop();
        });
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs args)
    {
        _viewport?.Dispose();
        _viewport = null;
        _visible = false;
        Stop();
        base.OnDetachedFromVisualTree(args);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs args)
    {
        base.OnPropertyChanged(args);
        if (args.Property == AnimationProperty)
        {
            Stop();
            TryStart();
        }

        if (args.Property == BoundsProperty || args.Property == StretchProperty ||
            args.Property == StretchDirectionProperty)
            UpdateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (_animation.IsActive || Source is not { } source || source.Size.Width <= 0 ||
            source.Size.Height <= 0) return;
        var (sourceRect, destination) = ImageRects(Bounds.Size, source.Size, Stretch, StretchDirection);
        context.DrawImage(source, sourceRect, destination);
    }

    private void TryStart()
    {
        if (!_visible || Animation is not { } animation) return;
        _animation.Start(animation,
            () => _visible && ReferenceEquals(Animation, animation),
            playback => new GifVisualHandler(playback, animation.DisplaySize.Width, animation.DisplaySize.Height),
            () =>
            {
                UpdateVisual();
                InvalidateVisual();
            });
    }

    private void UpdateVisual()
    {
        if (!_animation.IsActive) return;
        _animation.Update(Bounds.Size, new Presentation(Bounds.Size, Stretch, StretchDirection));
    }

    private void Stop()
    {
        _animation.Stop();
        InvalidateVisual();
    }

    private sealed record Presentation(Size Size, Stretch Stretch, StretchDirection Direction);

    private static (Rect Source, Rect Destination) ImageRects(Size viewportSize, Size imageSize, Stretch stretch,
        StretchDirection direction)
    {
        var viewport = new Rect(viewportSize);
        var scale = stretch.CalculateScaling(viewportSize, imageSize, direction);
        if (scale.X <= 0 || scale.Y <= 0) return default;
        var scaled = new Size(imageSize.Width * scale.X, imageSize.Height * scale.Y);
        var destination = viewport.CenterRect(new Rect(scaled)).Intersect(viewport);
        var source =
            new Rect(imageSize).CenterRect(
                new Rect(new Size(destination.Width / scale.X, destination.Height / scale.Y)));
        return (source, destination);
    }

    /// <summary>Draws immutable worker frames on the compositor without scheduling per-frame UI callbacks.</summary>
    private sealed class GifVisualHandler(GifPlayback animation, int width, int height)
        : GifAnimationVisual<Presentation>(animation)
    {
        protected override void DrawFrame(ImmediateDrawingContext context, GifPlayback playback,
            Presentation presentation)
        {
            var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature is null) return;
            using var lease = feature.Lease();
            var imageSize = new Size(width, height);
            var (source, destination) =
                ImageRects(presentation.Size, imageSize, presentation.Stretch, presentation.Direction);
            if (destination.Width <= 0 || destination.Height <= 0) return;
            playback.Draw(lease.SkCanvas,
                new SKRect((float)source.X, (float)source.Y, (float)source.Right, (float)source.Bottom),
                new SKRect((float)destination.X, (float)destination.Y, (float)destination.Right,
                    (float)destination.Bottom));
        }
    }
}
