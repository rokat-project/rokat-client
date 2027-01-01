using Avalonia;
using Avalonia.Controls;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Notifications;

namespace Rokat.Desktop.Controls.Settings;

/// <summary>Places the sample in the selected screen corner, leaving the other corner targets accessible.</summary>
public sealed class NotificationPreview : Decorator
{
    private const double MaxCardWidth = 250;
    private const double OppositeCornerWidth = 60;
    private const double OppositeCornerHeight = 44;

    public static readonly StyledProperty<DesktopNotificationPosition> PositionProperty =
        AvaloniaProperty.Register<NotificationPreview, DesktopNotificationPosition>(nameof(Position));

    private DesktopNotificationPosition? _arrangedPosition;

    static NotificationPreview()
    {
        AffectsArrange<NotificationPreview>(PositionProperty);
    }

    public DesktopNotificationPosition Position
    {
        get => GetValue(PositionProperty);
        set => SetValue(PositionProperty, value);
    }

    private static double CardWidth(double width) => Math.Clamp(width - OppositeCornerWidth, 0, MaxCardWidth);

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is not { } card) return default;
        var width = CardWidth(availableSize.Width);
        card.Measure(new Size(width, double.PositiveInfinity));
        return new Size(width + OppositeCornerWidth, card.DesiredSize.Height + OppositeCornerHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is not { } card) return finalSize;
        var width = CardWidth(finalSize.Width);
        var height = card.DesiredSize.Height;
        var right = Position is DesktopNotificationPosition.TopRight or DesktopNotificationPosition.BottomRight;
        var bottom = Position is DesktopNotificationPosition.BottomLeft or DesktopNotificationPosition.BottomRight;
        var origin = new Point(right ? finalSize.Width - width : 0, bottom ? finalSize.Height - height : 0);
        // Include any in-flight translation when the user changes corners again.
        var from = _arrangedPosition.HasValue && _arrangedPosition != Position && UiMotion.IsEnabled
            ? card.TranslatePoint(default, this)
            : null;
        _arrangedPosition = Position;
        card.Arrange(new Rect(origin, new Size(width, height)));
        if (from is { } start)
        {
            var delta = start - card.Bounds.Position;
            _ = UiMotion.Animate(card, null, UiMotion.Transform(x: delta.X, y: delta.Y),
                null, UiMotion.Transform(), UiMotion.EnterDuration);
        }

        return finalSize;
    }
}
