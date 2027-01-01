using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Rokat.Desktop.Controls.Audio;

/// <summary>Draws a responsive segmented microphone meter without per-frame collections or controls.</summary>
public sealed class MicrophoneLevelMeter : Control
{
    public static readonly StyledProperty<double> LevelProperty =
        AvaloniaProperty.Register<MicrophoneLevelMeter, double>(nameof(Level));

    public static readonly StyledProperty<double> PeakLevelProperty =
        AvaloniaProperty.Register<MicrophoneLevelMeter, double>(nameof(PeakLevel));

    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<MicrophoneLevelMeter, double>(nameof(Maximum), 1);

    public static readonly StyledProperty<bool> IsClippedProperty =
        AvaloniaProperty.Register<MicrophoneLevelMeter, bool>(nameof(IsClipped));

    public static readonly StyledProperty<IBrush?> ActiveBrushProperty =
        AvaloniaProperty.Register<MicrophoneLevelMeter, IBrush?>(nameof(ActiveBrush));

    public static readonly StyledProperty<IBrush?> InactiveBrushProperty =
        AvaloniaProperty.Register<MicrophoneLevelMeter, IBrush?>(nameof(InactiveBrush));

    public static readonly StyledProperty<IBrush?> WarningBrushProperty =
        AvaloniaProperty.Register<MicrophoneLevelMeter, IBrush?>(nameof(WarningBrush));

    public static readonly StyledProperty<IBrush?> ClipBrushProperty =
        AvaloniaProperty.Register<MicrophoneLevelMeter, IBrush?>(nameof(ClipBrush));

    public static readonly StyledProperty<double> TrackHeightProperty =
        AvaloniaProperty.Register<MicrophoneLevelMeter, double>(nameof(TrackHeight), 8);

    public static readonly StyledProperty<double> SegmentWidthProperty =
        AvaloniaProperty.Register<MicrophoneLevelMeter, double>(nameof(SegmentWidth), 12);

    public static readonly StyledProperty<double> SegmentGapProperty =
        AvaloniaProperty.Register<MicrophoneLevelMeter, double>(nameof(SegmentGap), 3);

    public double Level
    {
        get => GetValue(LevelProperty);
        set => SetValue(LevelProperty, value);
    }

    public double PeakLevel
    {
        get => GetValue(PeakLevelProperty);
        set => SetValue(PeakLevelProperty, value);
    }

    public double Maximum
    {
        get => GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public bool IsClipped
    {
        get => GetValue(IsClippedProperty);
        set => SetValue(IsClippedProperty, value);
    }

    public IBrush? ActiveBrush
    {
        get => GetValue(ActiveBrushProperty);
        set => SetValue(ActiveBrushProperty, value);
    }

    public IBrush? InactiveBrush
    {
        get => GetValue(InactiveBrushProperty);
        set => SetValue(InactiveBrushProperty, value);
    }

    public IBrush? WarningBrush
    {
        get => GetValue(WarningBrushProperty);
        set => SetValue(WarningBrushProperty, value);
    }

    public IBrush? ClipBrush
    {
        get => GetValue(ClipBrushProperty);
        set => SetValue(ClipBrushProperty, value);
    }

    public double TrackHeight
    {
        get => GetValue(TrackHeightProperty);
        set => SetValue(TrackHeightProperty, value);
    }

    public double SegmentWidth
    {
        get => GetValue(SegmentWidthProperty);
        set => SetValue(SegmentWidthProperty, value);
    }

    public double SegmentGap
    {
        get => GetValue(SegmentGapProperty);
        set => SetValue(SegmentGapProperty, value);
    }

    static MicrophoneLevelMeter()
    {
        AffectsRender<MicrophoneLevelMeter>(LevelProperty, PeakLevelProperty, MaximumProperty,
            IsClippedProperty, ActiveBrushProperty,
            InactiveBrushProperty, WarningBrushProperty, ClipBrushProperty, TrackHeightProperty,
            SegmentWidthProperty, SegmentGapProperty);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var gap = double.IsFinite(SegmentGap) ? Math.Max(0, SegmentGap) : 3;
        var preferredWidth = double.IsFinite(SegmentWidth) ? Math.Max(1, SegmentWidth) : 12;
        var count = Math.Clamp((int)(Bounds.Width / (preferredWidth + gap)), 1, 256);
        gap = Math.Min(gap, Bounds.Width / count / 2);
        var segmentWidth = (Bounds.Width - gap * (count - 1)) / count;
        var step = segmentWidth + gap;
        var trackHeight = double.IsFinite(TrackHeight) ? Math.Max(1, TrackHeight) : 8;
        var height = Math.Min(Bounds.Height, trackHeight);
        var top = (Bounds.Height - height) / 2;
        var maximum = double.IsFinite(Maximum) && Maximum > 0 ? Maximum : 1;
        var level = double.IsFinite(Level) ? Math.Clamp(Level / maximum, 0, 1) : 0;
        var peak = double.IsFinite(PeakLevel) ? Math.Clamp(PeakLevel / maximum, 0, 1) : 0;
        for (var i = 0; i < count; i++)
        {
            var fraction = (i + 1d) / count;
            var left = i * step;
            context.DrawRectangle(InactiveBrush, null, new Rect(left, top, segmentWidth, height));
            var filledWidth = Math.Clamp(level * Bounds.Width - left, 0, segmentWidth);
            var brush = fraction > 0.95 ? ClipBrush : fraction > 0.75 ? WarningBrush : ActiveBrush;
            if (filledWidth > 0)
                context.DrawRectangle(brush, null, new Rect(left, top, filledWidth, height));
            if (IsClipped && i == count - 1)
                context.DrawRectangle(ClipBrush, null, new Rect(left, top, segmentWidth, height));
        }

        if (!(peak > 0 && Bounds.Width >= 2)) return;
        var peakBrush = IsClipped || peak > 0.95 ? ClipBrush : peak > 0.75 ? WarningBrush : ActiveBrush;
        context.DrawRectangle(peakBrush, null,
            new Rect(Math.Clamp(peak * Bounds.Width - 1, 0, Bounds.Width - 2), 0, 2, Bounds.Height));
    }
}
