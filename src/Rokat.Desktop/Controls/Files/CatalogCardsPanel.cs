using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace Rokat.Desktop.Controls.Files;

/// <summary>Wraps uniform catalog cards and only realizes rows near the scroll viewport.</summary>
public sealed class CatalogCardsPanel : VirtualizingPanel
{
    public static readonly StyledProperty<bool> AdaptiveWidthProperty =
        AvaloniaProperty.Register<CatalogCardsPanel, bool>(nameof(AdaptiveWidth));

    // The managed file chooser uses the same virtualizing panel with its existing fixed thumbnail cells.
    public bool AdaptiveWidth
    {
        get => GetValue(AdaptiveWidthProperty);
        set => SetValue(AdaptiveWidthProperty, value);
    }

    private readonly SortedList<int, Card> _realized = [];
    private readonly Stack<Card> _recycled = [];
    private IScrollAnchorProvider? _anchors;
    private Rect _viewport;
    private Size _cell;
    private int _columns = 1;
    private int _rowCount;
    private int _measuredItemCount;
    private int _requestedIndex = -1;
    private bool _updatingLayout;

    static CatalogCardsPanel() => AffectsMeasure<CatalogCardsPanel>(AdaptiveWidthProperty);

    public CatalogCardsPanel()
    {
        EffectiveViewportChanged += OnViewportChanged;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _anchors = this.FindAncestorOfType<IScrollAnchorProvider>();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        UnregisterAnchors();
        _anchors = null;
        _viewport = default;
        _requestedIndex = -1;
        _recycled.Clear();
        base.OnDetachedFromVisualTree(e);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _measuredItemCount = Items.Count;
        if (_measuredItemCount == 0)
        {
            _rowCount = 0;
            return default;
        }

        _updatingLayout = true;
        try
        {
            // The template reserves identical label heights at each text scale. Measure a real
            // container to include its theme padding, margins and layout rounding in the cell size.
            var sample = _realized.Count == 0 ? Realize(0) : _realized.GetValueAtIndex(0).Container;
            double width;
            if (AdaptiveWidth)
            {
                const double minimum = 270;
                const double maximum = 340;
                width = double.IsFinite(availableSize.Width) ? Math.Max(1, availableSize.Width) : 300;
                _columns = Math.Max(1, (int)Math.Min(int.MaxValue, Math.Floor(width / minimum)));
                var cellWidth = Math.Min(maximum, width / _columns);
                sample.Measure(new Size(cellWidth, double.PositiveInfinity));
                _cell = new Size(cellWidth, sample.DesiredSize.Height);
            }
            else
            {
                sample.Measure(Size.Infinity);
                _cell = sample.DesiredSize;
                if (_cell.Width <= 0 || _cell.Height <= 0) return default;
                width = double.IsFinite(availableSize.Width) ? Math.Max(_cell.Width, availableSize.Width) : _cell.Width;
                var columnRatio = width / _cell.Width;
                // Rounded widths at fractional DPI can divide to just below an exact column count.
                if (UseLayoutRounding) columnRatio = Math.BitIncrement(columnRatio);
                _columns = (int)Math.Min(int.MaxValue, Math.Floor(columnRatio));
            }
            if (_cell.Width <= 0 || _cell.Height <= 0) return default;
            _rowCount = (_measuredItemCount - 1) / _columns + 1;
            var (firstRow, lastRow) = GetBufferedRows();
            var firstIndex = firstRow * _columns;
            var endIndex = (int)Math.Min(_measuredItemCount, (lastRow + 1L) * _columns);

            for (var slot = _realized.Count - 1; slot >= 0; slot--)
            {
                var index = _realized.GetKeyAtIndex(slot);
                if (index >= firstIndex && index < endIndex || index == _requestedIndex) continue;
                var card = _realized.GetValueAtIndex(slot).Container;
                if (!card.IsKeyboardFocusWithin && KeyboardNavigation.GetTabOnceActiveElement(ItemsControl!) != card)
                    RecycleAt(slot);
            }

            for (var index = firstIndex; index < endIndex; index++) Realize(index);
            foreach (var card in _realized.Values) card.Container.Measure(CardMeasureSize);
            if (_requestedIndex >= firstIndex && _requestedIndex < endIndex) _requestedIndex = -1;

            // Retain at most one spare row between passes. A large jump can reuse all removed
            // containers within the same pass without retaining a second viewport afterwards.
            while (_recycled.Count > _columns) _recycled.Pop();
            return new Size(width, _rowCount * _cell.Height);
        }
        finally
        {
            _updatingLayout = false;
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _updatingLayout = true;
        try
        {
            foreach (var (index, card) in _realized)
            {
                var bounds = GetCardBounds(index, finalSize.Width);
                card.Container.Arrange(bounds);
                if (card.Container.IsVisible && _viewport.Intersects(bounds))
                    _anchors?.RegisterAnchorCandidate(card.Container);
                else
                    _anchors?.UnregisterAnchorCandidate(card.Container);
            }

            return finalSize;
        }
        finally
        {
            _updatingLayout = false;
        }
    }

    protected override Control? ScrollIntoView(int index)
    {
        if (_updatingLayout || !IsMeasureValid || !IsArrangeValid || !IsEffectivelyVisible ||
            _cell.Width <= 0 || _cell.Height <= 0 ||
            Bounds.Width <= 0 || _measuredItemCount != Items.Count || (uint)index >= (uint)Items.Count) return null;

        if (ContainerFromIndex(index) is { IsArrangeValid: true } realized)
        {
            realized.BringIntoView();
            return realized;
        }

        // Keep the target alive through the first pass with the old viewport, including when
        // a keyboard request jumps outside the realized rows.
        _requestedIndex = index;
        Control container;
        _updatingLayout = true;
        try
        {
            container = Realize(index);
            container.Measure(CardMeasureSize);
            container.Arrange(GetCardBounds(index, Bounds.Width));
        }
        finally
        {
            _updatingLayout = false;
        }

        container.BringIntoView();
        InvalidateMeasure();
        return container;
    }

    protected override IInputElement? GetControl(NavigationDirection direction, IInputElement? from, bool wrap)
    {
        var index = from is Control control ? IndexFromContainer(control) : -1;
        // Like the horizontal WrapPanel, left/right and next/previous follow collection order.
        var target = direction switch
        {
            NavigationDirection.First => 0,
            NavigationDirection.Last => Items.Count - 1,
            NavigationDirection.Up => index - _columns,
            NavigationDirection.Down => index < 0 ? 0 : index + _columns,
            NavigationDirection.Right or NavigationDirection.Next => index + 1,
            NavigationDirection.Left or NavigationDirection.Previous => index - 1,
            _ => -1
        };
        if (_updatingLayout || !IsEffectivelyVisible || (uint)target >= (uint)Items.Count) return null;
        var container = ScrollIntoView(target) ?? ContainerFromIndex(target);
        if (container is not null || IsMeasureValid && IsArrangeValid) return container;

        // Direct keyboard navigation needs a container immediately. It has no deferred retry
        // like ItemsPresenter.ScrollIntoView, so finish any pending layout before a distant jump.
        var item = Items[target];
        UpdateLayout();
        return (uint)target < (uint)Items.Count && ReferenceEquals(item, Items[target]) ? ScrollIntoView(target) : null;
    }

    protected override Control? ContainerFromIndex(int index) =>
        _realized.TryGetValue(index, out var card) ? card.Container : null;

    protected override int IndexFromContainer(Control container)
    {
        foreach (var (index, card) in _realized)
            if (ReferenceEquals(card.Container, container)) return index;
        return -1;
    }

    protected override IEnumerable<Control> GetRealizedContainers() => Children;

    protected override void OnItemsChanged(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
    {
        // A new batch at the end leaves the realized rows and their images intact.
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewStartingIndex + e.NewItems?.Count == items.Count)
        {
            InvalidateMeasure();
            return;
        }
        // The catalog publishes complete snapshots. Clear index mappings before a restored
        // selection can request a container from the new collection.
        _requestedIndex = -1;
        _measuredItemCount = 0;
        for (var slot = _realized.Count - 1; slot >= 0; slot--) RecycleAt(slot);
        while (_recycled.Count > _columns) _recycled.Pop();
        InvalidateMeasure();
    }

    protected override void OnItemsControlChanged(ItemsControl? oldValue)
    {
        UnregisterAnchors();
        _realized.Clear();
        _recycled.Clear();
        _requestedIndex = -1;
        _measuredItemCount = 0;
        _rowCount = 0;
        _cell = default;
    }

    private void UnregisterAnchors()
    {
        if (_anchors is not { } anchors) return;
        foreach (var card in _realized.Values) anchors.UnregisterAnchorCandidate(card.Container);
    }

    private void OnViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        if (!(e.EffectiveViewport.Height > 0) || !double.IsFinite(e.EffectiveViewport.Bottom)) return;
        var previousRows = GetBufferedRows();
        _viewport = e.EffectiveViewport;
        if (GetBufferedRows() != previousRows) InvalidateMeasure();
    }

    private (int First, int Last) GetBufferedRows()
    {
        if (_rowCount == 0 || _cell.Height <= 0) return (0, 0);
        var lastRow = _rowCount - 1;
        var first = (int)Math.Clamp(Math.Floor(_viewport.Top / _cell.Height), 0, lastRow);
        var last = (int)Math.Clamp(Math.Ceiling(_viewport.Bottom / _cell.Height) - 1, first, lastRow);
        return (Math.Max(0, first - 1), Math.Min(lastRow, last + 1));
    }

    private Size CardMeasureSize => AdaptiveWidth ? new Size(_cell.Width, double.PositiveInfinity) : Size.Infinity;

    private Rect GetCardBounds(int index, double width)
    {
        var column = index % _columns;
        // An incomplete row uses the same columns as a full row at this width.
        var row = index / _columns;
        var gap = !AdaptiveWidth && _columns > 1 ? Math.Max(0, width - _columns * _cell.Width) / (_columns - 1) : 0;
        return new Rect(column * (_cell.Width + gap), row * _cell.Height, _cell.Width, _cell.Height);
    }

    private Control Realize(int index)
    {
        if (_realized.TryGetValue(index, out var card)) return card.Container;

        var generator = ItemContainerGenerator!;
        var item = Items[index];
        if (!generator.NeedsContainer(item, index, out var key))
            throw new InvalidOperationException("The catalog panel expects data items.");
        var container = key is not null && _recycled.TryPeek(out var spare) && Equals(spare.RecycleKey, key)
            ? _recycled.Pop().Container
            : generator.CreateContainer(item, index, key);
        generator.PrepareItemContainer(container, item, index);
        _realized.Add(index, new Card(container, key));
        InsertInternalChild(_realized.IndexOfKey(index), container);
        generator.ItemContainerPrepared(container, item, index);
        return container;
    }

    private void RecycleAt(int slot)
    {
        var card = _realized.GetValueAtIndex(slot);
        _realized.RemoveAt(slot);
        _anchors?.UnregisterAnchorCandidate(card.Container);
        ItemContainerGenerator!.ClearItemContainer(card.Container);
        RemoveInternalChild(card.Container);
        if (card.RecycleKey is not null) _recycled.Push(card);
    }

    private readonly record struct Card(Control Container, object? RecycleKey);
}
