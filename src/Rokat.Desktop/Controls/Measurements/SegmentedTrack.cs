using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Rokat.Desktop.Controls.Measurements;

/// <summary>Draws a shared segmented rail without quantizing the underlying slider or progress value.</summary>
public sealed class SegmentedTrack : Control
{
    public static readonly StyledProperty<double> MinimumProperty =
        AvaloniaProperty.Register<SegmentedTrack, double>(nameof(Minimum));

    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<SegmentedTrack, double>(nameof(Maximum), 100);

    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<SegmentedTrack, double>(nameof(Value));

    public static readonly StyledProperty<double> SegmentWidthProperty =
        AvaloniaProperty.Register<SegmentedTrack, double>(nameof(SegmentWidth), 12);

    public static readonly StyledProperty<double> SegmentGapProperty =
        AvaloniaProperty.Register<SegmentedTrack, double>(nameof(SegmentGap), 3);

    public static readonly StyledProperty<IBrush?> ActiveBrushProperty =
        AvaloniaProperty.Register<SegmentedTrack, IBrush?>(nameof(ActiveBrush));

    public static readonly StyledProperty<IBrush?> InactiveBrushProperty =
        AvaloniaProperty.Register<SegmentedTrack, IBrush?>(nameof(InactiveBrush));

    public static readonly StyledProperty<bool> IsDirectionReversedProperty =
        AvaloniaProperty.Register<SegmentedTrack, bool>(nameof(IsDirectionReversed));

    static SegmentedTrack()
    {
        AffectsRender<SegmentedTrack>(MinimumProperty, MaximumProperty, ValueProperty,
            SegmentWidthProperty, SegmentGapProperty, ActiveBrushProperty, InactiveBrushProperty,
            IsDirectionReversedProperty);
    }

    public double Minimum
    {
        get => GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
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

    public bool IsDirectionReversed
    {
        get => GetValue(IsDirectionReversedProperty);
        set => SetValue(IsDirectionReversedProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0) return;
        var gap = double.IsFinite(SegmentGap) ? Math.Max(0, SegmentGap) : 3;
        var preferredWidth = double.IsFinite(SegmentWidth) ? Math.Max(1, SegmentWidth) : 12;
        var count = Math.Clamp((int)(width / (preferredWidth + gap)), 1, 256);
        gap = Math.Min(gap, width / count / 2);
        var segmentWidth = (width - (count - 1) * gap) / count;
        var fraction = Maximum > Minimum && double.IsFinite(Value)
            ? Math.Clamp((Value - Minimum) / (Maximum - Minimum), 0, 1)
            : 0;
        var activeWidth = width * fraction;
        var activeBounds = new Rect(IsDirectionReversed ? width - activeWidth : 0, 0, activeWidth, height);
        for (var index = 0; index < count; index++)
        {
            var segment = new Rect(index * (segmentWidth + gap), 0, segmentWidth, height);
            context.DrawRectangle(InactiveBrush, null, segment);
            if (activeWidth <= 0) continue;
            using (context.PushClip(activeBounds))
            {
                context.DrawRectangle(ActiveBrush, null, segment);
            }
        }
    }
}
