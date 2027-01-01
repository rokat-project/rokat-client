using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Presentation;

namespace Rokat.Desktop.Controls;

/// <summary>Hosts a bounded stack of operation results above a workspace, dialog or chat timeline.</summary>
public sealed class NotificationHost : Decorator
{
    public static readonly AttachedProperty<NotificationHost?> ComposerHostProperty =
        AvaloniaProperty.RegisterAttached<NotificationHost, Control, NotificationHost?>("ComposerHost", inherits: true);

    public static NotificationHost? GetComposerHost(Control control) => control.GetValue(ComposerHostProperty);
    public static void SetComposerHost(Control control, NotificationHost? value) => control.SetValue(ComposerHostProperty, value);

    private const double CardWidth = 392;
    private const double Inset = 12;
    private readonly CardPanel _cards;
    private readonly ScrollViewer _viewport;
    private long _newestResult;

    public bool AboveComposer { get; set; }

    public NotificationHost()
    {
        _cards = new CardPanel(this);
        Child = _viewport = new ScrollViewer
        {
            Classes = { "notificationViewport" },
            Background = null,
            Content = _cards,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Focusable = false
        };
    }

    internal static NotificationHost Find(StatusStack source)
    {
        // The composer and its feedback share a scope, but the feedback belongs to the timeline.
        if (source.AboveComposer && GetComposerHost(source) is { } composerHost) return composerHost;

        // An explicit host keeps input, z-order and keyboard navigation inside the current modal.
        foreach (var panel in source.GetVisualAncestors().OfType<Panel>())
            foreach (var host in panel.Children.OfType<NotificationHost>())
                if (!host.AboveComposer) return host;

        // Standalone windows and detached viewers share one host in their own overlay layer.
        var layer = OverlayLayer.GetOverlayLayer(source) ??
                    throw new InvalidOperationException("Notifications require an overlay layer.");
        var existing = layer.Children.OfType<NotificationHost>().FirstOrDefault();
        if (existing is not null) return existing;
        var fallback = new NotificationHost { Width = layer.Bounds.Width, Height = layer.Bounds.Height };
        layer.SizeChanged += (_, e) =>
        {
            fallback.Width = e.NewSize.Width;
            fallback.Height = e.NewSize.Height;
        };
        layer.Children.Add(fallback);
        return fallback;
    }

    internal void Add(StatusCard card) => _cards.Add(card);
    internal void Remove(StatusCard card)
    {
        _cards.Remove(card);
        RefreshOrder();
    }

    internal void RefreshOrder()
    {
        var results = new HashSet<StatusLifetime>();
        foreach (var card in _cards.Cards)
        {
            if (card.CurrentLifetime is not { IsDismissed: false } clock) continue;
            // Several views can describe the same transfer. Present it only once in this scope.
            UiMotion.SetIsShown(card, results.Add(clock));
        }

        if (results.Count > StatusLifetime.MaximumVisible)
        {
            var overflow = results.OrderByDescending(clock => clock.IsPaused)
                .ThenByDescending(clock => clock.StartedAt).Skip(StatusLifetime.MaximumVisible).ToArray();
            foreach (var clock in overflow) clock.Dismiss();
        }

        _cards.InvalidateArrange();
        var newest = results.Count == 0 ? 0 : results.Max(clock => clock.StartedAt);
        if (newest <= _newestResult) return;
        _newestResult = newest;
        if (!IsPointerOver && !IsKeyboardFocusWithin) _viewport.ScrollToHome();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // A notification must never contribute to SizeToContent, an Auto row or a scroll extent.
        _viewport.Measure(ViewportSize(availableSize));
        return default;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = ViewportSize(finalSize);
        _viewport.Measure(size);
        var height = Math.Min(size.Height, _viewport.DesiredSize.Height);
        // If a bottom stack starts scrolling, expanding its viewport would move the active
        // button upwards. Keep its top edge fixed until the pointer and focus leave.
        if (AboveComposer && _cards.IsInUse && _cards.DesiredSize.Height > size.Height &&
            _viewport.Bounds.Height > 0)
            height = Math.Min(height, _viewport.Bounds.Height);
        var x = AboveComposer ? (finalSize.Width - size.Width) / 2 : finalSize.Width - size.Width - Inset;
        var y = AboveComposer ? finalSize.Height - height - Inset : Inset;
        _viewport.Arrange(new Rect(Math.Max(0, x), Math.Max(0, y), size.Width, height));
        return finalSize;
    }

    private static Size ViewportSize(Size size) =>
        new(Math.Clamp(size.Width - 2 * Inset, 0, CardWidth), Math.Max(0, size.Height - 2 * Inset));

    /// <summary>Arranges only visuals so that each card retains its own logical owner and commands.</summary>
    private sealed class CardPanel(NotificationHost host) : Control
    {
        private const double Spacing = 8;
        private readonly List<StatusCard> _arranged = [];
        private double _leadingSpace;
        internal IEnumerable<StatusCard> Cards => VisualChildren.Cast<StatusCard>();
        internal bool IsInUse => IsPointerOver || IsKeyboardFocusWithin;
        private StatusCard? ActiveCard => !IsInUse ? null :
            _arranged.Find(card => card.IsVisible && card.IsPointerOver) ??
            _arranged.Find(card => card.IsVisible && card.IsKeyboardFocusWithin);

        internal void Add(StatusCard card)
        {
            VisualChildren.Add(card);
            InvalidateMeasure();
        }

        internal void Remove(StatusCard card)
        {
            _arranged.Remove(card);
            VisualChildren.Remove(card);
            InvalidateMeasure();
        }

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);
            if ((change.Property == IsPointerOverProperty || change.Property == IsKeyboardFocusWithinProperty) && !IsInUse)
            {
                InvalidateMeasure();
                host.InvalidateArrange();
            }
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var active = ActiveCard;
            double height = 0, incoming = 0;
            foreach (var card in Cards.Where(card => card.IsVisible))
            {
                card.Measure(new Size(availableSize.Width, double.PositiveInfinity));
                height += card.DesiredSize.Height + Spacing;
                if (active is not null && host.AboveComposer && !_arranged.Contains(card))
                    incoming += card.DesiredSize.Height + Spacing;
            }
            height = Math.Max(0, height - Spacing);
            _leadingSpace = 0;
            if (active is not null)
            {
                // Preserve the active card's position and the visible scroll range when a
                // neighbour expires. Only the overlay retains space, and only while in use.
                var before = _arranged.TakeWhile(card => card != active).Where(card => card.IsVisible)
                    .Sum(card => card.DesiredSize.Height + Spacing);
                _leadingSpace = Math.Max(0, active.Bounds.Top - before);
                var visibleEnd = host._viewport.Offset.Y + host._viewport.Bounds.Height;
                height = Math.Max(height + _leadingSpace, visibleEnd + incoming);
            }
            return new Size(availableSize.Width, height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            // While a user operates a card, extend the stack away from their pointer or focus.
            if (!IsInUse)
                _arranged.Clear();
            else
                _arranged.RemoveAll(card => !card.IsVisible);

            var incoming = Cards.Where(card => card.IsVisible && !_arranged.Contains(card))
                .OrderByDescending(card => card.DisplayOrder).ToArray();
            if (host.AboveComposer && finalSize.Height <= host.Bounds.Height - 2 * Inset)
                _arranged.InsertRange(0, incoming);
            else
                _arranged.AddRange(incoming);

            var y = _leadingSpace;
            foreach (var card in _arranged)
            {
                card.Arrange(new Rect(0, y, finalSize.Width, card.DesiredSize.Height));
                y += card.DesiredSize.Height + Spacing;
            }
            return finalSize;
        }
    }
}
