using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Rokat.Desktop.Controls.Overlay;

/// <summary>Draws the themed overlay background with a soft alpha fade while leaving participant content untouched.</summary>
public sealed class GameOverlayBackdrop : Control
{
    public static readonly StyledProperty<IBrush?> BackgroundProperty =
        AvaloniaProperty.Register<GameOverlayBackdrop, IBrush?>(nameof(Background));

    private const double FadeWidth = 4;
    private Size _maskSize;
    private LinearGradientBrush? _horizontalMask;
    private LinearGradientBrush? _verticalMask;

    public IBrush? Background
    {
        get => GetValue(BackgroundProperty);
        set => SetValue(BackgroundProperty, value);
    }

    static GameOverlayBackdrop()
    {
        AffectsRender<GameOverlayBackdrop>(BackgroundProperty);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Background is not { } background || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var size = Bounds.Size;
        if (_maskSize != size || _horizontalMask is null || _verticalMask is null)
        {
            _maskSize = size;
            _horizontalMask = CreateMask(Math.Min(FadeWidth / size.Width, .5), false);
            _verticalMask = CreateMask(Math.Min(FadeWidth / size.Height, .5), true);
        }

        var bounds = new Rect(size);
        using (context.PushOpacityMask(_horizontalMask, bounds))
        using (context.PushOpacityMask(_verticalMask, bounds))
        {
            context.DrawRectangle(background, null, bounds);
        }
    }

    private static LinearGradientBrush CreateMask(double fade, bool vertical)
    {
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(vertical ? 0 : 1, vertical ? 1 : 0, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Colors.Transparent, 0),
                new GradientStop(Colors.White, fade),
                new GradientStop(Colors.White, 1 - fade),
                new GradientStop(Colors.Transparent, 1)
            ]
        };
    }
}
