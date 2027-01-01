using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Rokat.Desktop.Infrastructure.Collections;

/// <summary>Shares vertical reorder geometry and row visuals while each view owns input, access and commit rules.</summary>
internal sealed class VerticalReorderDrag<TItem> where TItem : class
{
    private Row[] _rows = [];
    private Border? _draggedRow, _dropRow;
    private TranslateTransform? _dragTransform;
    private int _sourceIndex = -1;
    private double _origin;

    public TItem? Item { get; private set; }
    public bool IsActive => _draggedRow is not null;
    public bool IsDragging { get; private set; }
    public int DropIndex { get; private set; }
    public IEnumerable<TItem> Items => _rows.Select(row => row.Item);

    public void Begin(TItem item, Border draggedRow, IEnumerable<Border> rows, Visual list, double origin,
        int initialIndex)
    {
        _rows = [.. rows.Select(row => new Row(row, (TItem)row.DataContext!,
                row.TranslatePoint(default, list)?.Y ?? 0, row.Bounds.Height))
            .OrderBy(row => row.Top)];
        _sourceIndex = Array.FindIndex(_rows, row => EqualityComparer<TItem>.Default.Equals(row.Item, item));
        _draggedRow = draggedRow;
        Item = item;
        _origin = origin;
        DropIndex = initialIndex;
    }

    public bool Update(double position)
    {
        if (_draggedRow is not { } draggedRow) return false;
        var delta = position - _origin;
        if (!IsDragging && Math.Abs(delta) < 4) return false;
        IsDragging = true;
        var transform = _dragTransform ??= new TranslateTransform();
        transform.Y = delta;
        if (!ReferenceEquals(draggedRow.RenderTransform, transform))
            draggedRow.RenderTransform = transform;
        draggedRow.Opacity = 0.7;
        draggedRow.ZIndex = 1;

        if (_sourceIndex < 0) throw new InvalidOperationException("The dragged item is missing from the row snapshot.");
        var source = _rows[_sourceIndex];
        var center = source.Top + source.Height / 2 + delta;
        var dropIndex = FindDropIndex(_rows, Item, center);
        DropIndex = dropIndex;
        var dropRow = dropIndex != _sourceIndex && dropIndex < _rows.Length ? _rows[dropIndex].Control : null;
        if (ReferenceEquals(_dropRow, dropRow)) return true;
        ClearDropMarker();
        _dropRow = dropRow;
        dropRow?.Classes.Add(dropIndex < _sourceIndex ? "dropBefore" : "dropAfter");

        return true;
    }

    private static int FindDropIndex(ReadOnlySpan<Row> rows, TItem? item, double center)
    {
        var comparer = EqualityComparer<TItem>.Default;
        var index = 0;
        foreach (var row in rows)
            if (row.Top + row.Height / 2 < center && !comparer.Equals(row.Item, item)) index++;
        return index;
    }

    public void Reset()
    {
        ClearDropMarker();
        if (_draggedRow is { } row)
        {
            row.RenderTransform = null;
            row.Opacity = 1;
            row.ZIndex = 0;
        }

        _draggedRow = null;
        _dragTransform = null;
        _sourceIndex = -1;
        Item = null;
        _rows = [];
        IsDragging = false;
    }

    private void ClearDropMarker()
    {
        _dropRow?.Classes.Remove("dropBefore");
        _dropRow?.Classes.Remove("dropAfter");
        _dropRow = null;
    }

    private sealed record Row(Border Control, TItem Item, double Top, double Height);
}
