using System.Globalization;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Rokat.Desktop.Converters;

/// <summary>Fades the bottom edge only when a passive message preview is vertically clipped.</summary>
public sealed class ClippedMessagePreviewMaskConverter : IMultiValueConverter
{
    public static ClippedMessagePreviewMaskConverter Instance { get; } = new();

    private static readonly IBrush Fade = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(Colors.White, 0),
            new GradientStop(Colors.White, 0.78),
            new GradientStop(Colors.Transparent, 1)
        ]
    };

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) =>
        values.Count == 2 && values[0] is Size extent && values[1] is Size viewport &&
        viewport.Height > 0 && extent.Height > viewport.Height + 0.5 ? Fade : null;
}
