using Avalonia;
using Avalonia.Controls;

namespace Rokat.Desktop.Controls.Voice;

/// <summary>Arranges voice participants in equal-width rows that adapt to the available room width.</summary>
public sealed class AdaptiveVoiceTilePanel : Panel
{
    private const double MinimumColumnWidth = 196;
    private const double MaximumTileWidth = 540;
    private const double Spacing = 12;

    public static readonly StyledProperty<double> ViewportHeightProperty =
        AvaloniaProperty.Register<AdaptiveVoiceTilePanel, double>(nameof(ViewportHeight));

    static AdaptiveVoiceTilePanel()
    {
        AffectsMeasure<AdaptiveVoiceTilePanel>(ViewportHeightProperty);
    }

    public double ViewportHeight
    {
        get => GetValue(ViewportHeightProperty);
        set => SetValue(ViewportHeightProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children.Count == 0) return default;
        var (columns, tile) = GetLayout(availableSize.Width);
        foreach (var child in Children) child.Measure(tile);
        var rows = (Children.Count + columns - 1) / columns;
        return new Size(columns * tile.Width + (columns - 1) * Spacing, rows * tile.Height + (rows - 1) * Spacing);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children.Count == 0) return finalSize;

        var (columns, tile) = GetLayout(finalSize.Width);
        for (var index = 0; index < Children.Count; index++)
        {
            var row = index / columns;
            var x = index % columns * (tile.Width + Spacing);
            var y = row * (tile.Height + Spacing);
            Children[index].Arrange(new Rect(x, y, tile.Width, tile.Height));
        }

        return finalSize;
    }

    private (int Columns, Size Tile) GetLayout(double availableWidth)
    {
        var columns = Children.Count > 1 && availableWidth >= 2 * MinimumColumnWidth + Spacing ? 2 : 1;
        var width = Math.Min(MaximumTileWidth, (availableWidth - (columns - 1) * Spacing) / columns);
        // The scroll presenter measures with infinite height. Use its viewport to fit complete rows
        // where possible and keep the minimum useful tile height when scrolling is unavoidable.
        var rows = (Children.Count + columns - 1) / columns;
        var height = width * 0.63;
        if (ViewportHeight > 0 && rows > 1)
            height = Math.Min(height, Math.Floor((ViewportHeight - (rows - 1) * Spacing) / rows));
        return (columns, new Size(width, Math.Clamp(height, 144, 228)));
    }
}
