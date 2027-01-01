using Avalonia;
using Avalonia.Controls;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Measures responsive bot card fields in their final column count before virtualized row height is estimated.</summary>
public sealed class BotCardFieldsPanel : Panel
{
    private int _columns = 1;

    protected override Size MeasureOverride(Size availableSize)
    {
        _columns = Children.Count > 1 && double.IsFinite(availableSize.Width) && availableSize.Width >= 360 ? 2 : 1;
        var cellWidth = availableSize.Width / _columns;
        double desiredWidth = 0, cellHeight = 0;
        foreach (var child in Children)
        {
            child.Measure(new Size(cellWidth, double.PositiveInfinity));
            desiredWidth = Math.Max(desiredWidth, child.DesiredSize.Width);
            cellHeight = Math.Max(cellHeight, child.DesiredSize.Height);
        }

        var rows = (Children.Count + _columns - 1) / _columns;
        return new Size(desiredWidth * _columns, cellHeight * rows);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var rows = (Children.Count + _columns - 1) / _columns;
        if (rows == 0) return finalSize;
        var cellWidth = finalSize.Width / _columns;
        var cellHeight = finalSize.Height / rows;
        for (var index = 0; index < Children.Count; index++)
        {
            var row = index / _columns;
            Children[index].Arrange(new Rect(index % _columns * cellWidth, row * cellHeight,
                cellWidth, cellHeight));
        }
        return finalSize;
    }
}
