using Avalonia;
using Avalonia.Controls;

namespace Rokat.Desktop.Controls.Servers;

/// <summary>Keeps server cover viewports at three to one so every surface displays the same published crop.</summary>
public sealed class ServerCoverFrame : Decorator
{
    private const double AspectRatio = 3;

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsFinite(availableSize.Width)
            ? availableSize.Width
            : double.IsFinite(availableSize.Height)
                ? availableSize.Height * AspectRatio
                : 1536;
        if (double.IsFinite(availableSize.Height)) width = Math.Min(width, availableSize.Height * AspectRatio);
        var size = new Size(Math.Max(0, width), Math.Max(0, width / AspectRatio));
        Child?.Measure(size);
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var width = Math.Min(finalSize.Width, finalSize.Height * AspectRatio);
        Child?.Arrange(new Rect((finalSize.Width - width) / 2, 0, width, width / AspectRatio));
        return finalSize;
    }
}
