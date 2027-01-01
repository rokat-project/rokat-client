using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Preserves realized chat rows during history insertion and delegates scroll anchoring to a single owner.</summary>
public sealed class ChatVirtualizingStackPanel : VirtualizingStackPanel
{
    private bool _awaitingViewport;
    private bool _preservingHistoryViewport;
    private bool _anchorRegistrationSuppressed;
    private double _preservedHeight;
    private long _revision;

    public ChatVirtualizingStackPanel()
    {
        EffectiveViewportChanged += (_, _) =>
        {
            if (!_awaitingViewport) return;
            _awaitingViewport = false;
            InvalidateMeasure();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _awaitingViewport = false;
            _preservingHistoryViewport = false;
            _anchorRegistrationSuppressed = false;
            _preservedHeight = 0;
            _revision++;
        };
    }

    internal void WaitForViewportUpdate(double minimumHeight = 0)
    {
        _awaitingViewport = true;
        _preservingHistoryViewport = true;
        _preservedHeight = Math.Max(DesiredSize.Height, minimumHeight);
        InvalidateMeasure();
        var revision = ++_revision;
        // A hidden pane may never receive a new viewport. Do not leave it suspended.
        Dispatcher.UIThread.Post(() =>
        {
            if (revision != _revision) return;
            var awaiting = _awaitingViewport;
            _awaitingViewport = false;
            _preservingHistoryViewport = false;
            _preservedHeight = 0;
            if (awaiting) InvalidateMeasure();
            else InvalidateArrange();
        }, DispatcherPriority.Loaded);
    }

    internal void RefreshAnchorOwnership()
    {
        if (!_anchorRegistrationSuppressed || _preservingHistoryViewport ||
            this.FindAncestorOfType<ChatTimeline>()?.OwnsScrollAnchor != false) return;
        // A completed explicit anchor may not require another layout by itself.
        // Let the next arrange register the ordinary reading candidates again.
        _anchorRegistrationSuppressed = false;
        InvalidateArrange();
    }

    internal double? FirstRowStart =>
        !_preservingHistoryViewport && FirstRealizedIndex == 0 &&
        ContainerFromIndex(0) is { IsMeasureValid: true, IsArrangeValid: true } first &&
        LayoutInformation.GetPreviousArrangeBounds(first) is { } slot && double.IsFinite(slot.Y)
            ? slot.Y
            : null;

    protected override Size MeasureOverride(Size availableSize)
    {
        return _awaitingViewport ? new Size(DesiredSize.Width, _preservedHeight) : base.MeasureOverride(availableSize);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var result = base.ArrangeOverride(finalSize);
        // The presenter otherwise tracks a top-row candidate while the timeline
        // explicitly holds the last row or a reading anchor, moving the offset twice.
        if ((_preservingHistoryViewport || this.FindAncestorOfType<ChatTimeline>()?.OwnsScrollAnchor == true) &&
            this.GetVisualAncestors().OfType<ChatScrollViewer>().FirstOrDefault() is { } viewer)
        {
            foreach (var child in Children)
                viewer.UnregisterAnchorCandidate(child);
            _anchorRegistrationSuppressed = true;
        }
        else
        {
            _anchorRegistrationSuppressed = false;
        }

        return result;
    }
}
