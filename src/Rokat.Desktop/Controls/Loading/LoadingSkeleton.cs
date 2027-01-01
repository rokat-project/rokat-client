using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.Controls.Loading;

public enum LoadingSkeletonKind
{
    Rows,
    Messages,
    Text,
    Image,
    Profile,
    Avatar
}

/// <summary>Draws stable content-shaped placeholders with one shared clock for visible pending resources.</summary>
public sealed class LoadingSkeleton : Control
{
    public static readonly StyledProperty<LoadingSkeletonKind> KindProperty =
        AvaloniaProperty.Register<LoadingSkeleton, LoadingSkeletonKind>(nameof(Kind));

    public static readonly StyledProperty<int> RowsProperty =
        AvaloniaProperty.Register<LoadingSkeleton, int>(nameof(Rows), 4);

    public static readonly StyledProperty<TimeSpan> ShowDelayProperty =
        AvaloniaProperty.Register<LoadingSkeleton, TimeSpan>(nameof(ShowDelay), LoadingSkeletonDelay.DefaultDuration);

    public static readonly StyledProperty<object?> DelayContextProperty =
        AvaloniaProperty.Register<LoadingSkeleton, object?>(nameof(DelayContext));

    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<LoadingSkeleton, IBrush?>(nameof(Fill));

    internal static readonly StyledProperty<CornerRadius> CornerRadiusProperty =
        AvaloniaProperty.Register<LoadingSkeleton, CornerRadius>("CornerRadius", new CornerRadius(4));

    private static readonly StyledProperty<IBrush?> BackgroundProperty =
        AvaloniaProperty.Register<LoadingSkeleton, IBrush?>("Background");

    private static readonly HashSet<Control> Visible = [];
    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static readonly DispatcherTimer Timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly LoadingSkeletonDelay _showDelay;
    private ImageViewportObserver? _viewport;
    private bool _attached;
    private bool _inViewport;
    private IBrush? _mediaFill;

    static LoadingSkeleton()
    {
        AffectsRender<LoadingSkeleton>(KindProperty, RowsProperty, FillProperty, BackgroundProperty,
            CornerRadiusProperty);
        Timer.Tick += (_, _) =>
        {
            foreach (var skeleton in Visible) skeleton.InvalidateVisual();
        };
    }

    public LoadingSkeleton()
    {
        _showDelay = new LoadingSkeletonDelay(UpdateClock);
        IsHitTestVisible = false;
        ClipToBounds = true;
        Bind(FillProperty, this.GetResourceObservable("RokatMutedBrush"));
        Bind(BackgroundProperty, this.GetResourceObservable("RokatSurfaceBrush"));
        Bind(CornerRadiusProperty, this.GetResourceObservable("ControlCornerRadius"));
    }

    public LoadingSkeletonKind Kind
    {
        get => GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public int Rows
    {
        get => GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
    }

    public TimeSpan ShowDelay
    {
        get => GetValue(ShowDelayProperty);
        set => SetValue(ShowDelayProperty, value);
    }

    public object? DelayContext
    {
        get => GetValue(DelayContextProperty);
        set => SetValue(DelayContextProperty, value);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == FillProperty) _mediaFill = CreateMediaFill(Fill);
        if (!(change.Property == ShowDelayProperty || change.Property == DelayContextProperty ||
            change.Property == IsVisibleProperty || change.Property == DataContextProperty)) return;

        _showDelay.Reset();
        UpdateClock();
    }

    internal static IBrush? CreateMediaFill(IBrush? fill)
    {
        if (fill is not ISolidColorBrush solid) return fill;
        var edge = Color.FromArgb((byte)(solid.Color.A * .65), solid.Color.R, solid.Color.G, solid.Color.B);
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops = [new GradientStop(edge, 0), new GradientStop(solid.Color, .5), new GradientStop(edge, 1)]
        }.ToImmutable();
    }

    internal static void DrawMedia(DrawingContext context, Rect bounds, IBrush? background,
        IBrush? fill, CornerRadius radius, bool avatar = false)
    {
        var rounded = new RoundedRect(bounds, radius);
        if (avatar) context.DrawEllipse(background, null, bounds);
        else context.DrawRectangle(background, null, rounded);
        using var opacity = context.PushOpacity(CurrentOpacity);
        if (avatar) context.DrawEllipse(fill, null, bounds);
        else context.DrawRectangle(fill, null, rounded);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        UiMotion.AnimationSettingsChanged += UpdateClock;
        _viewport = new ImageViewportObserver(this, visible =>
        {
            _inViewport = visible;
            UpdateClock();
        });
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        UiMotion.AnimationSettingsChanged -= UpdateClock;
        _viewport?.Dispose();
        _viewport = null;
        _inViewport = false;
        UpdateClock();
        base.OnDetachedFromVisualTree(e);
    }

    private void UpdateClock()
    {
        var show = _showDelay.Update(_attached && _inViewport && IsEffectivelyVisible, ShowDelay);
        Track(this, show);
        InvalidateVisual();
    }

    internal static void Track(Control control, bool visible)
    {
        var changed = visible && UiMotion.IsEnabled ? Visible.Add(control) : Visible.Remove(control);
        if (!changed) return;
        if (Visible.Count > 0) Timer.Start();
        else Timer.Stop();
        control.InvalidateVisual();
    }

    private static double CurrentOpacity => UiMotion.IsEnabled
        ? .23 + .12 * (1 - Math.Cos(Clock.Elapsed.TotalSeconds * Math.PI / .6)) / 2
        : .3;

    protected override Size MeasureOverride(Size availableSize)
    {
        return new Size(
            double.IsFinite(availableSize.Width) ? availableSize.Width : 240,
            Kind switch
            {
                LoadingSkeletonKind.Profile => 260,
                LoadingSkeletonKind.Image => 120,
                LoadingSkeletonKind.Messages => Math.Clamp(Rows, 1, 12) * 76,
                _ => Math.Clamp(Rows, 1, 12) * 48
            });
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (ShowDelay > TimeSpan.Zero && (!_attached || !_inViewport || !_showDelay.HasElapsed)) return;
        var width = Bounds.Width;
        if (width <= 0 || Bounds.Height <= 0) return;
        var radius = GetValue(CornerRadiusProperty);
        switch (Kind)
        {
            case LoadingSkeletonKind.Image:
            case LoadingSkeletonKind.Avatar:
                DrawMedia(context, new Rect(Bounds.Size), GetValue(BackgroundProperty), _mediaFill, radius,
                    Kind == LoadingSkeletonKind.Avatar);
                return;
            case LoadingSkeletonKind.Profile:
                {
                    DrawMedia(context, new Rect(0, 0, width, 106), GetValue(BackgroundProperty), _mediaFill, radius);
                    var avatar = new Rect(16, 60, 94, 94);
                    context.DrawEllipse(GetValue(BackgroundProperty), null, avatar.Inflate(4));
                    DrawMedia(context, avatar, GetValue(BackgroundProperty), _mediaFill, radius, true);
                    using var profileOpacity = context.PushOpacity(CurrentOpacity);
                    Bar(16, 174, Math.Max(0, width - 32) * .55, 14);
                    Bar(16, 202, Math.Max(0, width - 32) * .86, 10);
                    Bar(16, 222, Math.Max(0, width - 32) * .68, 10);
                    return;
                }
            case LoadingSkeletonKind.Rows:
            case LoadingSkeletonKind.Messages:
            case LoadingSkeletonKind.Text:
            default:
                break;
        }

        using var opacity = context.PushOpacity(CurrentOpacity);
        var messages = Kind == LoadingSkeletonKind.Messages;
        var rowHeight = messages ? 76 : 48;
        for (var row = 0; row < Math.Clamp(Rows, 1, 12); row++)
        {
            var y = row * rowHeight + 10d;
            var x = Kind == LoadingSkeletonKind.Text ? 12d : 58;
            if (y >= Bounds.Height) break;
            if (Kind != LoadingSkeletonKind.Text)
                context.DrawEllipse(Fill, null, new Point(30, y + 18), 18, 18);
            var remaining = Math.Max(0, width - x - 16);
            Bar(x, y + 3, remaining * (row % 3 == 0 ? .45 : .62), 10);
            Bar(x, y + 22, remaining * (row % 2 == 0 ? .85 : .65), 9);
            if (messages) Bar(x, y + 40, remaining * .55, 9);
        }

        return;

        void Bar(double x, double y, double w, double h)
        {
            if (w > 0) context.DrawRectangle(Fill, null, new RoundedRect(new Rect(x, y, w, h), radius));
        }
    }
}
