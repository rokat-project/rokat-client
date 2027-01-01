using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.ViewModels.Chat;
using Serilog;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Owns conversation positioning, reading anchors and history paging over a virtualized Avalonia message list.</summary>
public sealed partial class ChatTimeline : ListBox
{
    private static readonly StyledProperty<double> ChatFontSizeProperty =
        AvaloniaProperty.Register<ChatTimeline, double>("ChatFontSize");

    private static readonly StyledProperty<double> ChatLineHeightProperty =
        AvaloniaProperty.Register<ChatTimeline, double>("ChatLineHeight");

    public static readonly DirectProperty<ChatTimeline, bool> IsPositioningProperty =
        AvaloniaProperty.RegisterDirect<ChatTimeline, bool>(nameof(IsPositioning), control => control.IsPositioning);

    public static readonly DirectProperty<ChatTimeline, bool> IsInitialPositioningProperty =
        AvaloniaProperty.RegisterDirect<ChatTimeline, bool>(nameof(IsInitialPositioning),
            control => control.IsInitialPositioning);

    public static readonly DirectProperty<ChatTimeline, bool> IsReadingHistoryProperty =
        AvaloniaProperty.RegisterDirect<ChatTimeline, bool>(nameof(IsReadingHistory),
            control => control.IsReadingHistory);

    private static readonly ConditionalWeakTable<TextChatViewModel, Dictionary<Guid, Position>> Positions = new();
    private readonly HashSet<Models.Chat.ChatMessageItem> _observed = [];
    private readonly Dictionary<Control, Models.Chat.ChatMessageItem> _observedContainers = [];
    private TextChatViewModel? _owner;
    private Guid? _channel;
    private Window? _window;
    private ChatScrollViewer? _viewport;
    private Mode _mode = Mode.Tail;
    private Anchor? _anchor;
    private Position? _restore;
    private Models.Chat.ChatMessageItem? _mutationAnchor;
    private Anchor? _mutationViewportAnchor;
    private int _mutationAnchorIndex;
    private int _mutationIndexShift;
    private double _mutationItemHeight;
    private long _generation;
    private bool _attached;

    private bool _isPositioning = true,
        _queued,
        _applying,
        _updating,
        _loadingOlder,
        _loadingNewer,
        _readingEnabled = true;

    private bool _historyPositionReady;
    private bool _isInitialPositioning = true;
    private bool _isReadingHistory;
    private CancellationTokenSource? _positionRequest;
    private long _lastReadingReportAt = long.MinValue;
    private long _lastRememberAt = long.MinValue;
    private const long ReadingReportIntervalMs = 80;
    private const long RememberIntervalMs = 120;
    public bool IsPositioning => _isPositioning;
    public bool IsInitialPositioning => _isInitialPositioning;
    public bool IsReadingHistory => _isReadingHistory;

    internal bool OwnsScrollAnchor =>
        IsPositioning || _mode == Mode.Tail || _anchor is not null || _applying || _updating;

    public event Action? ContentChanged;
    protected override Type StyleKeyOverride => typeof(ListBox);

    public ChatTimeline()
    {
        _tail = new ChatTail(this, QueuePosition);
        Bind(ChatFontSizeProperty, this.GetResourceObservable("RokatChatFontSize"));
        Bind(ChatLineHeightProperty, this.GetResourceObservable("RokatChatLineHeight"));
        ContainerPrepared += (_, args) => ObserveContainer(args.Container);
        ContainerClearing += (_, args) => UnobserveContainer(args.Container);
        DataContextChanged += (_, _) => ObserveOwner();
        AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            _window = TopLevel.GetTopLevel(this) as Window;
            if (_window is not null) _window.PropertyChanged += WindowChanged;
            ObserveOwner();
            foreach (var container in GetRealizedContainers()) ObserveContainer(container);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _attached = false;
            CancelAppend();
            Remember();
            _generation++;
            _queued = false;
            CancelPositionRequest();
            if (_window is not null) _window.PropertyChanged -= WindowChanged;
            _window = null;
            ObserveViewport(null);
            UnobserveRows();
            UnobserveOwner();
            ClearUnreadBoundary();
            _owner?.SetViewActive(false);
            _owner = null;
        };
        LayoutUpdated += (_, _) => OnLayout();
        AddHandler(AttachmentCard.PreviewGeometryChangingEvent, (_, _) => CaptureAnchor());
        AddHandler(LinkPreviewList.PreviewGeometryChangingEvent, (_, _) => CaptureAnchor());
        AddHandler(GotFocusEvent, (_, args) =>
        {
            var row = (args.Source as Visual)?.GetVisualAncestors().OfType<ListBoxItem>().FirstOrDefault();
            if (row is not null && IndexFromContainer(row) >= 0) KeyboardNavigation.SetTabOnceActiveElement(this, row);
        }, RoutingStrategies.Bubble, true);
        ChatScrollInput.Attach(this, BeginUserScroll, FinishUserScroll, FollowLatest);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // Capture before text is remeasured, even when the viewport contains only
        // images or plain messages and has no file excerpt emitting geometry events.
        if (change.Property == ChatFontSizeProperty || change.Property == ChatLineHeightProperty) CaptureAnchor();
    }

    public void SetReadingEnabled(bool enabled)
    {
        _readingEnabled = enabled;
        ReportReading(true);
    }

    public void FollowLatest()
    {
        ClearUnreadBoundary();
        CancelAppend();
        _viewport?.StopScrolling();
        if (_owner?.PendingMessageNavigationId is { } pending) _owner.ConsumePendingMessageNavigation(pending);
        _generation++;
        _queued = false;
        _mode = Mode.Tail;
        _anchor = null;
        _restore = null;
        // The latest window is already in memory during an ordinary send.
        // Keep it positioned while the outgoing row is added instead of rebuilding it from the archive.
        if (_historyPositionReady && _owner is { IsInitialHistoryLoading: false, HasNewerHistory: false })
        {
            SetPositioning(false);
            RefreshReadingHistory();
            ReportReading(true);
            QueuePosition();
            return;
        }

        SetPositioning(true);
        RefreshReadingHistory();
        ReportReading(true);
        UiEvent.Observe(RestoreHistoryPositionAsync());
    }

    public void EnsureEditorVisible(Control panel, bool takeFocus)
    {
        var generation = _generation;
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _generation || _window is null || !panel.IsAttachedToVisualTree() ||
                !panel.IsEffectivelyVisible ||
                panel.DataContext is not Models.Chat.ChatMessageItem { IsEditing: true } item || _owner is null ||
                item.Message.ChannelId != _channel || !_owner.Messages.Contains(item)) return;
            _anchor = null;
            if (takeFocus && panel.GetVisualDescendants().OfType<TextBox>().FirstOrDefault() is { } editor)
            {
                editor.Focus();
                editor.CaretIndex = editor.Text?.Length ?? 0;
            }

            _window.UpdateLayout();
            panel.BringIntoView();
        }, DispatcherPriority.Background);
    }

    private void ObserveOwner()
    {
        if (!_attached) return;
        var owner = DataContext as TextChatViewModel;
        if (ReferenceEquals(owner, _owner)) return;
        Remember();
        UnobserveOwner();
        UnobserveRows();
        ClearUnreadBoundary();
        _owner?.SetViewActive(false);
        _owner = owner;
        if (owner is not null)
        {
            owner.PropertyChanged += OwnerChanged;
            owner.Messages.CollectionChanged += RowsChanged;
            owner.MessagesUpdating += Updating;
            owner.MessagesUpdated += Updated;
            owner.NavigationMessenger.Register<ChatTimeline, NavigateToMessageRequest, Guid>(
                this, owner.NavigationToken,
                static (timeline, message) => timeline.NavigateToMessage(message.MessageId));
        }

        _channel = null;
        OpenChannel();
    }

    private void UnobserveOwner()
    {
        if (_owner is not { } owner) return;
        owner.PropertyChanged -= OwnerChanged;
        owner.Messages.CollectionChanged -= RowsChanged;
        owner.MessagesUpdating -= Updating;
        owner.MessagesUpdated -= Updated;
        owner.NavigationMessenger.Unregister<NavigateToMessageRequest, Guid>(this, owner.NavigationToken);
    }

    private void NavigateToMessage(Guid messageId)
    {
        if (_owner?.Messages.FirstOrDefault(item => item.Message.MessageId == messageId) is not { } target) return;
        if (_owner.PendingMessageNavigationId == messageId)
        {
            OpenChannel();
            return;
        }

        BeginUserScroll(true);
        _mode = Mode.Reading;
        ScrollIntoView(target);
        _window?.UpdateLayout();
        _anchor = new Anchor(messageId, 12, Sequence: target.Message.Sequence);
        _owner.ReportHistoryViewport(target.Message.Sequence, target.Message.Sequence, target.Message.Sequence, false);
        InvalidateArrange();
        ReportReading(true);
    }

    private void OwnerChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_owner?.SelectedSummary?.Id != _channel) OpenChannel();
        if (args.PropertyName == nameof(TextChatViewModel.IsInitialHistoryLoading))
        {
            if (_owner is { IsInitialHistoryLoading: true } && !IsPositioning) OpenChannel();
            else if (IsPositioning) QueuePosition();
        }

        RefreshUnreadBoundary();
        RefreshReadingHistory();
        ContentChanged?.Invoke();
    }

    private void OpenChannel()
    {
        CancelAppend();
        _viewport?.StopScrolling();
        _generation++;
        _queued = false;
        _updating = false;
        _anchor = null;
        UnobserveRows();
        KeyboardNavigation.SetTabOnceActiveElement(this, null);
        var channelChanged = _channel != _owner?.SelectedSummary?.Id;
        _channel = _owner?.SelectedSummary?.Id;
        if (channelChanged) ClearUnreadBoundary();
        RefreshUnreadBoundary(capture: channelChanged);
        _restore = _owner is { } owner && _channel is { } channel
            ? Positions.GetOrCreateValue(owner).GetValueOrDefault(channel)
            : null;
        if (_owner?.PendingMessageNavigationId is { } pending)
        {
            var target = _owner.Messages.FirstOrDefault(item =>
                item.Message.MessageId == pending && item.Message.ChannelId == _channel);
            if (target is not null)
                _restore = new Position(new Anchor(pending, 12, Sequence: target.Message.Sequence), 0, false);
            else _owner.ConsumePendingMessageNavigation(pending);
        }

        _mode = _restore?.Tail == false ? Mode.Reading : Mode.Tail;
        SetPositioning(true, true);
        ReportReading(true);
        UiEvent.Observe(RestoreHistoryPositionAsync());
        // A history reload can retain the same containers without preparing them again.
        foreach (var container in GetRealizedContainers()) ObserveContainer(container);
    }

    private void CancelPositionRequest()
    {
        var previous = _positionRequest;
        _positionRequest = null;
        previous?.Cancel();
        previous?.Dispose();
    }

    private void SetPositioning(bool value, bool initial = false)
    {
        SetAndRaise(IsPositioningProperty, ref _isPositioning, value);
        if (!value || initial)
            SetAndRaise(IsInitialPositioningProperty, ref _isInitialPositioning, value);
    }

    private async Task RestoreHistoryPositionAsync()
    {
        CancelPositionRequest();
        _historyPositionReady = false;
        if (_owner is not { } owner || _channel is not { } channel) return;
        var generation = _generation;
        var source = _positionRequest = new CancellationTokenSource();
        var token = source.Token;
        try
        {
            var sequence = _restore is { Tail: false, Anchor.Sequence: > 0 } position
                ? position.Anchor.Sequence
                : (long?)null;
            await owner.RestoreHistoryPositionAsync(channel, sequence, token);
            if (token.IsCancellationRequested || generation != _generation || !ReferenceEquals(owner, _owner) ||
                owner.SelectedSummary?.Id != channel) return;
            _historyPositionReady = true;
            QueuePosition();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ReportViewportFailure(exception);
            if (!token.IsCancellationRequested && generation == _generation)
            {
                _historyPositionReady = true;
                QueuePosition();
            }
        }
        finally
        {
            if (ReferenceEquals(_positionRequest, source))
            {
                _positionRequest = null;
                source.Dispose();
            }
        }
    }

    private void RowsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (_owner?.SelectedSummary?.Id != _channel) OpenChannel();
        if (_updating && _mutationAnchor is { } reading && _owner is { } owner)
        {
            var index = owner.Messages.IndexOf(reading);
            if (index >= 0)
            {
                _mutationIndexShift += index - _mutationAnchorIndex;
                _mutationAnchorIndex = index;
            }
            else
            {
                _mutationAnchor = null;
            }
        }

        if (args.Action == NotifyCollectionChangedAction.Reset)
        {
            UnobserveRows();
            KeyboardNavigation.SetTabOnceActiveElement(this, null);
        }
        else if (args.OldItems is not null)
        {
            foreach (Models.Chat.ChatMessageItem item in args.OldItems)
                if (_observed.Remove(item))
                    item.PropertyChanged -= RowChanged;
        }

        if (_updating) return;
        RefreshUnreadBoundary();
        if (_mode == Mode.Tail || IsPositioning) QueuePosition();
        ContentChanged?.Invoke();
    }

    private void Updating(object? sender, EventArgs args)
    {
        if (_owner?.SelectedSummary?.Id != _channel) OpenChannel();
        CaptureAppendTail();
        CaptureAnchor();
        _mutationViewportAnchor = _anchor ?? (_mode == Mode.Tail && !IsPositioning ? Capture() : null);
        _mutationAnchor = _mutationViewportAnchor is { } anchor ? FindMessage(anchor) : null;
        _mutationAnchorIndex = _mutationAnchor is not null ? _owner!.Messages.IndexOf(_mutationAnchor) : -1;
        _mutationIndexShift = 0;
        // Match the virtualizing panel's estimate before its realized range moves.
        // Updating the viewport before measure keeps the old reading row realized,
        // rather than realizing the new prefix and synchronously scrolling back.
        var measured = _mutationAnchor is not null
            ? GetRealizedContainers().Where(row => row is { IsMeasureValid: true, DesiredSize.Height: > 0 }).ToArray()
            : [];
        _mutationItemHeight = measured.Length > 0 ? measured.Average(row => row.DesiredSize.Height) : 0;
        _updating = true;
    }

    private void Updated(object? sender, EventArgs args)
    {
        if (_mutationAnchor is not null && _mutationIndexShift != 0 && _mutationItemHeight > 0 &&
            _viewport is { } viewport && !IsPositioning)
        {
            // Cache pruning rebases the same visible rows in tail mode as well as while reading.
            // Keep their pixel anchor through the rebase instead of recycling their image cards.
            _anchor ??= _mutationViewportAnchor;
            // Once the range origin becomes unstable, the panel estimates positions
            // from absolute indexes, not by adding a page height to its old offset.
            // Aim at the existing row first; OnLayout restores its exact surface Y.
            var origin = ItemsPanelRoot is { } panel && Y(panel, viewport) is { } y
                ? y + viewport.Offset.Y
                : Padding.Top;
            var offset = Math.Max(0, origin + _mutationAnchorIndex * _mutationItemHeight + 0.5);
            if (ItemsPanelRoot is ChatVirtualizingStackPanel preservingPanel)
            {
                // A tall visible attachment can make the new estimated origin exceed the old
                // extent. Admit that origin before measuring so the old range is not discarded.
                preservingPanel.WaitForViewportUpdate(offset + viewport.Viewport.Height);
                _window?.UpdateLayout();
            }

            viewport.Offset = new Vector(viewport.Offset.X, Math.Min(offset, ChatTail.MaxOffset(viewport)));
        }

        _mutationAnchor = null;
        _mutationViewportAnchor = null;
        _updating = false;
        RefreshUnreadBoundary();
        AnimateOutgoingAppend();
        if (_mode == Mode.Tail || IsPositioning) QueuePosition();
        InvalidateArrange();
        ContentChanged?.Invoke();
    }

    private void OnLayout()
    {
        ObserveViewport(Scroll as ChatScrollViewer);
        if (!_applying && !_updating && !IsPositioning && _viewport is { } viewport)
        {
            if (_anchor is { } anchor)
            {
                _anchor = null;
                if (anchor.Attempts < 3)
                {
                    _applying = true;
                    try
                    {
                        if (FindSurface(anchor) is { } surface && Y(surface, viewport) is { } y)
                        {
                            if (Math.Abs(y - anchor.ViewportY) > 0.5)
                            {
                                // Keep the anchor through the follow-up layout: native scroll
                                // anchoring may revise its origin again after this correction.
                                _anchor = anchor with { Attempts = anchor.Attempts + 1 };
                                viewport.Offset += new Vector(0, y - anchor.ViewportY);
                                InvalidateArrange();
                            }
                        }
                        else if (FindMessage(anchor) is { } item)
                        {
                            // An estimated origin can jump outside the realized range. Restore
                            // the actual message before applying its pixel position on the next pass.
                            _anchor = anchor with { Attempts = anchor.Attempts + 1 };
                            ScrollIntoView(item);
                            InvalidateArrange();
                        }
                    }
                    finally
                    {
                        _applying = false;
                    }
                }
            }
            else if (_mode == Mode.Tail && !viewport.IsWheelScrolling && !_tail.IsAnimating)
            {
                if (!_tail.Align(viewport) && Items.Count > 0 && ContainerFromIndex(Items.Count - 1) is null)
                    QueuePosition();
            }
            if (_mode == Mode.Reading && _anchor is null && IsEffectivelyVisible &&
                ItemsPanelRoot is ChatVirtualizingStackPanel { FirstRowStart: > 0.5 })
                CorrectReadingHistoryStart(viewport);
        }

        ConsumeVisibleMessageNavigation();
        RefreshReadingHistory();
        ReportReading();
        Remember();
        (ItemsPanelRoot as ChatVirtualizingStackPanel)?.RefreshAnchorOwnership();
    }

    private void ConsumeVisibleMessageNavigation()
    {
        if (_applying || _updating || IsPositioning || _window is null || _viewport is not { } viewport ||
            _owner?.PendingMessageNavigationId is not { } messageId ||
            _owner.Messages.FirstOrDefault(item =>
                item.Message.MessageId == messageId && item.Message.ChannelId == _channel) is not { } message) return;
        var anchor = new Anchor(messageId, 12, Sequence: message.Message.Sequence);
        if (FindSurface(anchor) is { } surface && Y(surface, viewport) is { } y &&
            y < viewport.Viewport.Height && y + surface.Bounds.Height > 0)
            _owner.ConsumePendingMessageNavigation(messageId);
    }

    private void QueuePosition()
    {
        if (_tail.IsAnimating && !IsPositioning) return;
        if (_queued || _window is null || _applying || !_historyPositionReady) return;
        _queued = true;
        var generation = _generation;
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _generation) return;
            _queued = false;
            if (_tail.IsAnimating && !IsPositioning) return;
            if (_window is null || _owner is not { } owner || owner.SelectedSummary?.Id != _channel ||
                owner.IsInitialHistoryLoading || !ReferenceEquals(ItemsSource, owner.Messages) || _updating) return;
            if (!IsPositioning && _mode != Mode.Tail) return;
            _applying = true;
            try
            {
                // Realize a pending tail insertion before deciding whether a jump is needed.
                // ScrollIntoView on an unmeasured tail can recycle every visible row and image.
                if (!IsPositioning)
                {
                    _window.UpdateLayout();
                    if (_viewport is { } pendingViewport) _tail.RealizeAppendedTail(_window, pendingViewport);
                }

                RefreshUnreadBoundary();
                var target = IsPositioning && _restore is { Tail: false, Anchor: { } saved }
                    ? FindMessage(saved)
                    : owner.Messages.LastOrDefault();
                // A realized tail already has measurable geometry. Bringing it into view again
                // can drop the bottom padding for a tall row, then aligning restores it visibly.
                var isInitialTailRestore = IsInitialPositioning && _restore is null or { Tail: true } &&
                                           owner.PendingMessageNavigationId is null;
                var tailAligned = target is not null && isInitialTailRestore &&
                                  TryAlignInitialTail(target, generation, owner);
                if (generation != _generation || !ReferenceEquals(owner, _owner) ||
                    owner.SelectedSummary?.Id != _channel || !ReferenceEquals(ItemsSource, owner.Messages))
                    return;
                if (target is not null && (IsPositioning || ContainerFromIndex(Items.Count - 1) is null) &&
                    !tailAligned)
                    ScrollIntoView(target);
                _window.UpdateLayout();
                if (Scroll is not ScrollViewer viewport) return;
                if (IsPositioning && _restore is { Tail: false } position)
                {
                    var isMessageNavigation = position.Anchor is { } destination &&
                                              owner.PendingMessageNavigationId == destination.MessageId;
                    if (position.Anchor is { } reading && FindSurface(reading) is { } surface &&
                        Y(surface, viewport) is { } y)
                        viewport.Offset += new Vector(0, y - reading.ViewportY);
                    else if (!isMessageNavigation) viewport.Offset = new Vector(viewport.Offset.X, position.Offset);
                    if (isMessageNavigation || position.Anchor is { IsUnreadBoundary: true })
                        _anchor = position.Anchor;
                    if (position.Anchor is { IsUnreadBoundary: true } unread)
                        FindSurface(unread)?.Focus(NavigationMethod.Directional);
                }
                else
                {
                    if (IsInitialPositioning) CorrectHistoryStart(viewport);
                    _tail.Align(viewport);
                }

                _restore = null;
                SetPositioning(false);
                if (owner.PendingMessageNavigationId is not null) InvalidateArrange();
            }
            catch (Exception exception)
            {
                ReportViewportFailure(exception);
            }
            finally
            {
                _applying = false;
                ReportReading();
                Remember();
            }
        }, DispatcherPriority.Background);
    }

    private void CaptureAnchor()
    {
        if (_mode == Mode.Tail || IsPositioning || _applying || _anchor is not null) return;
        _anchor = Capture();
        InvalidateArrange();
    }

    private Anchor? Capture()
    {
        if (_viewport is not { } viewport || _owner is null) return null;
        Control? row = null;
        var topmostY = double.PositiveInfinity;
        var viewportHeight = viewport.Viewport.Height;
        foreach (var container in GetRealizedContainers())
        {
            if (container.DataContext is not Models.Chat.ChatMessageItem item || item.Message.ChannelId != _channel ||
                !TryGetVisibleTop(container, viewport, viewportHeight, out var y) || y >= topmostY) continue;

            row = container;
            topmostY = y;
        }

        if (row?.DataContext is not Models.Chat.ChatMessageItem message) return null;
        var surface = VisibleSurface(row, viewport);
        var file = (surface as AttachmentCard)?.Attachment;
        return Y(surface, viewport) is { } top
            ? new Anchor(message.Message.MessageId, top, file?.FileId, file?.AttachmentId, message.Message.Sequence)
            : null;
    }

    private Control? FindSurface(Anchor anchor)
    {
        if (FindMessage(anchor) is not { } item ||
            ContainerFromIndex(Items.IndexOf(item)) is not { } row) return null;
        if (anchor.IsUnreadBoundary) return FindUnreadMarker(row);
        return anchor.FileId is { } file
            ? row.GetVisualDescendants().OfType<AttachmentCard>()
                  .FirstOrDefault(card =>
                      card.Attachment?.FileId == file && card.Attachment?.AttachmentId == anchor.AttachmentId) ??
              MessageBody(row)
            : MessageBody(row);
    }

    private Models.Chat.ChatMessageItem? FindMessage(Anchor anchor)
    {
        if (anchor.IsUnreadBoundary) return UnreadRow is { } unread && unread.Message.Sequence == anchor.Sequence
            ? unread
            : null;
        return _owner?.Messages.FirstOrDefault(item => item.Message.MessageId == anchor.MessageId) ??
               (anchor.Sequence > 0
                   ? _owner?.Messages.Where(item => item.Message.Sequence > 0)
                       .MinBy(item => Math.Abs(item.Message.Sequence - anchor.Sequence))
                   : null);
    }

    private static Control MessageBody(Control row)
    {
        return row.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(border => border.Classes.Contains("messageRow")) ?? row;
    }

    private static Control VisibleSurface(Control row, ScrollViewer viewport)
    {
        var body = MessageBody(row);
        if (Y(body, viewport) is not < 0) return body;
        var surface = body;
        var topmostY = double.PositiveInfinity;
        var viewportHeight = viewport.Viewport.Height;
        foreach (var visual in row.GetVisualDescendants())
        {
            if (visual is not AttachmentCard { IsEffectivelyVisible: true } card ||
                !TryGetVisibleTop(card, viewport, viewportHeight, out var y) || y >= topmostY) continue;

            surface = card;
            topmostY = y;
        }

        return surface;
    }

    private void ObserveViewport(ChatScrollViewer? viewport)
    {
        if (ReferenceEquals(viewport, _viewport)) return;
        if (_viewport is { } previous)
        {
            previous.WheelStarted -= BeginUserScroll;
            previous.WheelFinished -= FinishUserScroll;
            previous.WheelStep -= WheelStep;
            previous.ScrollChanged -= Scrolled;
            previous.StopScrolling();
        }

        _viewport = viewport;
        if (viewport is null) return;

        viewport.WheelStarted += BeginUserScroll;
        viewport.WheelFinished += FinishUserScroll;
        viewport.WheelStep += WheelStep;
        viewport.ScrollChanged += Scrolled;
    }

    private void BeginUserScroll(bool up)
    {
        CancelAppend();
        if (_owner?.PendingMessageNavigationId is { } pending) _owner.ConsumePendingMessageNavigation(pending);
        CancelPositionRequest();
        _historyPositionReady = true;
        _generation++;
        _queued = false;
        _restore = null;
        _anchor = null;
        _mode = Mode.Reading;
        SetPositioning(false);
        RefreshUnreadBoundary();
    }

    private void FinishUserScroll(bool up)
    {
        var generation = _generation;
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _generation || _viewport is not { IsWheelScrolling: false } viewport) return;
            _mode = !up && _owner?.HasNewerHistory == false && _tail.IsNearEnd(viewport)
                ? Mode.Tail
                : Mode.Reading;
            if (_mode == Mode.Tail) ClearUnreadBoundary();
            RefreshReadingHistory();
            Remember(true);
            UiEvent.Observe(up ? RequestOlderAsync() : RequestNewerAsync());
            ReportReading(true);
        }, DispatcherPriority.Background);
    }

    private void WheelStep(double delta)
    {
        if (!_updating && !IsPositioning && !_applying) _anchor ??= Capture();
        if (_anchor is { } anchor) _anchor = anchor with { ViewportY = anchor.ViewportY - delta, Attempts = 0 };
    }

    private void Scrolled(object? sender, ScrollChangedEventArgs args)
    {
        if (!ReferenceEquals(args.Source, sender)) return;
        RefreshReadingHistory();
        Remember();
        ReportReading();
        switch (args.OffsetDelta.Y)
        {
            case < 0:
                UiEvent.Observe(RequestOlderAsync());
                break;
            case > 0:
                UiEvent.Observe(RequestNewerAsync());
                break;
        }
    }

    private void RefreshReadingHistory()
    {
        if (IsPositioning || _mode != Mode.Reading || _owner is not { SelectedSummary.CanRead: true } owner ||
            _viewport is not { } viewport)
        {
            RefreshHistoryJumpLabel(false);
            SetAndRaise(IsReadingHistoryProperty, ref _isReadingHistory, false);
            return;
        }

        var unreadBelow = IsUnreadBelowViewport();
        RefreshHistoryJumpLabel(unreadBelow);
        var showJump = unreadBelow || owner.HasNewerHistory || (Items.Count > 0 && !_tail.IsNearEnd(viewport));
        SetAndRaise(IsReadingHistoryProperty, ref _isReadingHistory, showJump);
    }

    private async Task RequestOlderAsync()
    {
        if (_loadingOlder || _updating || IsPositioning || _applying || _anchor is not null || _mode != Mode.Reading ||
            _viewport is not { } viewport ||
            _owner is not
            { IsHistoryLoading: false, HasMoreHistory: true, SelectedSummary.CanRead: true } owner) return;
        var bottom = ChatTail.MaxOffset(viewport);
        var preloadThreshold = Math.Min(Math.Max(220, viewport.Viewport.Height * 1.75), Math.Max(160, bottom * 0.35));
        if (viewport.Offset.Y > preloadThreshold) return;
        _loadingOlder = true;
        try
        {
            await owner.LoadOlderHistoryAsync();
        }
        catch (Exception exception)
        {
            ReportViewportFailure(exception);
        }
        finally
        {
            _loadingOlder = false;
        }
    }

    private async Task RequestNewerAsync()
    {
        if (_loadingNewer || _updating || IsPositioning || _applying || _anchor is not null || _mode != Mode.Reading ||
            _viewport is not { } viewport ||
            _owner is not
            { IsHistoryLoading: false, HasNewerHistory: true, SelectedSummary.CanRead: true } owner) return;
        var bottom = ChatTail.MaxOffset(viewport);
        var preloadThreshold = Math.Min(Math.Max(220, viewport.Viewport.Height * 1.75), Math.Max(160, bottom * 0.35));
        if (bottom - viewport.Offset.Y > preloadThreshold) return;
        _loadingNewer = true;
        try
        {
            await owner.LoadNewerHistoryAsync();
        }
        catch (Exception exception)
        {
            ReportViewportFailure(exception);
        }
        finally
        {
            _loadingNewer = false;
        }
    }

    private static void ReportViewportFailure(Exception error) =>
        Log.Logger.WriteSafeFailure(error, "MessageViewportAnchor");

    private void Remember(bool force = false)
    {
        if (IsPositioning || _applying || _updating || _anchor is not null || _owner is not { } owner ||
            owner.SelectedSummary?.Id != _channel || _channel is not { } channel || _viewport is null ||
            !IsEffectivelyVisible) return;
        var now = Environment.TickCount64;
        if (!force && (_viewport.IsWheelScrolling ||
                       (_lastRememberAt != long.MinValue && now - _lastRememberAt < RememberIntervalMs))) return;
        if (Capture() is not { } anchor) return;

        Positions.GetOrCreateValue(owner)[channel] = new Position(anchor, _viewport.Offset.Y, _mode == Mode.Tail);
        _lastRememberAt = now;
    }

    private void ObserveContainer(Control container)
    {
        if (container.DataContext is not Models.Chat.ChatMessageItem item) return;
        if (_observedContainers.TryGetValue(container, out var previous) && ReferenceEquals(previous, item)) return;
        UnobserveContainer(container);
        _observedContainers[container] = item;
        container.AddHandler(KeyDownEvent, OnRowKeyDown, RoutingStrategies.Bubble);
        if (_observed.Add(item)) item.PropertyChanged += RowChanged;
    }

    private void UnobserveContainer(Control container)
    {
        container.RemoveHandler(KeyDownEvent, OnRowKeyDown);
        if (_observedContainers.Remove(container, out var item) &&
            !_observedContainers.ContainsValue(item) && _observed.Remove(item))
            item.PropertyChanged -= RowChanged;
    }

    private void UnobserveRows()
    {
        foreach (var item in _observed) item.PropertyChanged -= RowChanged;
        foreach (var container in _observedContainers.Keys) container.RemoveHandler(KeyDownEvent, OnRowKeyDown);
        _observed.Clear();
        _observedContainers.Clear();
    }

    private void OnRowKeyDown(object? sender, KeyEventArgs args)
    {
        // Let the nested editor/player/scroller handle its key first, then stop
        // unhandled navigation from reaching the outer ScrollViewer and ListBox.
        if (!ChatScrollInput.OwnsNavigationKey(this, args.Source) &&
            args.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)
            args.Handled = true;
    }

    private void RowChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_viewport?.IsWheelScrolling == true) return;
        if (!_updating) ContentChanged?.Invoke();
        if (sender is Models.Chat.ChatMessageItem { IsEditing: true } item &&
            args.PropertyName is nameof(Models.Chat.ChatMessageItem.IsEditing) or nameof(Models.Chat.ChatMessageItem.EditText))
        {
            _anchor = null;
            var editor = ContainerFromIndex(Items.IndexOf(item))?.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault();
            if (editor?.Parent is Control panel)
                EnsureEditorVisible(panel, args.PropertyName == nameof(Models.Chat.ChatMessageItem.IsEditing));
        }
        else if (args.PropertyName is nameof(Models.Chat.ChatMessageItem.IsEditing) or nameof(Models.Chat.ChatMessageItem.EditText) or
                 nameof(Models.Chat.ChatMessageItem.PlainContent) or nameof(Models.Chat.ChatMessageItem.CanEdit)
                 or nameof(Models.Chat.ChatMessageItem.CanDelete) or nameof(Models.Chat.ChatMessageItem.CreatedAtText))
        {
            CaptureAnchor();
        }
    }

    private void ReportReading(bool immediate = false)
    {
        if (_owner is not { } owner) return;
        var viewport = _viewport;
        var window = _window;
        if (!immediate && (_applying || viewport?.IsWheelScrolling == true)) return;
        var now = Environment.TickCount64;
        if (!immediate && _lastReadingReportAt != long.MinValue &&
            now - _lastReadingReportAt < ReadingReportIntervalMs) return;
        _lastReadingReportAt = now;
        var visible = !IsPositioning && !_applying && !_updating && _anchor is null &&
                      window is { IsVisible: true } && IsEffectivelyVisible && viewport is not null &&
                      ReferenceEquals(ItemsSource, owner.Messages) && Intersects(viewport, window);
        var active = visible && _readingEnabled && window is { IsActive: true };
        owner.SetViewActive(active);
        if (!visible || viewport is null || window is null) return;

        owner.BeginVisiblePollReport();
        var viewportHeight = viewport.Viewport.Height;
        var first = long.MaxValue;
        Models.Chat.ChatMessageItem? latestRow = null;
        foreach (var row in GetRealizedContainers())
        {
            if (row.DataContext is not Models.Chat.ChatMessageItem message ||
                !TryGetVisibleTop(row, viewport, viewportHeight, out _) || !Intersects(row, window)) continue;

            if (message.Message.Sequence > 0) first = Math.Min(first, message.Message.Sequence);
            if (message.Message.Sequence > (latestRow?.Message.Sequence ?? 0)) latestRow = message;
            if (active) owner.ReportVisiblePoll(message.PollCard);
        }

        owner.EndVisiblePollReport();
        if (latestRow is null) return;

        owner.ReportHistoryViewport(first, latestRow.Message.Sequence, first, _mode == Mode.Tail && !owner.HasNewerHistory);
        if (active) owner.ReportVisibleMessage(latestRow.Message);
    }

    private void WindowChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (_window is not { IsVisible: true, WindowState: not WindowState.Minimized }) CancelAppend();
        ReportReading();
    }

    private void CorrectReadingHistoryStart(ScrollViewer viewport)
    {
        _applying = true;
        try
        {
            CorrectHistoryStart(viewport);
        }
        finally
        {
            _applying = false;
        }
        UiEvent.Observe(RequestOlderAsync());
    }

    private void CorrectHistoryStart(ScrollViewer viewport)
    {
        if (ItemsPanelRoot is not ChatVirtualizingStackPanel { FirstRowStart: > 0.5 and var oldStart } panel ||
            _window is not { } window) return;

        var offset = viewport.Offset;
        var generation = _generation;
        // The panel keeps its estimated origin until it measures the first row at offset zero.
        viewport.Offset = offset.WithY(0);
        window.UpdateLayout();
        if (panel.FirstRowStart is > 0.5)
        {
            panel.InvalidateMeasure();
            window.UpdateLayout();
        }
        if (generation != _generation || !ReferenceEquals(Scroll, viewport)) return;

        // Move the offset by the same amount as the rows to preserve their screen positions.
        var startShift = (panel.FirstRowStart ?? oldStart) - oldStart;
        var restoredOffset = Math.Max(0, offset.Y + startShift);
        viewport.Offset = offset.WithY(restoredOffset);
        window.UpdateLayout();
    }

    private bool TryAlignInitialTail(Models.Chat.ChatMessageItem target, long generation, TextChatViewModel owner)
    {
        var window = _window;
        if (window is null || Scroll is not ScrollViewer viewport ||
            !double.IsFinite(viewport.Viewport.Height) || viewport.Viewport.Height <= 0)
            return false;

        var targetIndex = Items.Count - 1;
        if (targetIndex < 0 || !ReferenceEquals(Items[targetIndex], target)) return false;

        // Refresh the estimate for the new channel before moving to its estimated extent.
        window.UpdateLayout();
        if (!IsCurrentInitialTailPosition(window, viewport, generation, owner)) return false;
        if (!double.IsFinite(viewport.Extent.Height) || !double.IsFinite(viewport.Viewport.Height) ||
            viewport.Viewport.Height <= 0) return false;

        viewport.Offset = new Vector(viewport.Offset.X, ChatTail.MaxOffset(viewport));
        window.UpdateLayout();
        if (!IsCurrentInitialTailPosition(window, viewport, generation, owner)) return false;

        if (ContainerFromIndex(targetIndex) is not { IsMeasureValid: true, IsArrangeValid: true } tail ||
            !ReferenceEquals(tail.DataContext, target) || tail.Bounds.Height <= 0)
            return false;

        return _tail.Align(viewport);
    }

    private bool IsCurrentInitialTailPosition(Window window, ScrollViewer viewport, long generation,
        TextChatViewModel owner)
    {
        return generation == _generation && ReferenceEquals(window, _window) && ReferenceEquals(viewport, Scroll) &&
               ReferenceEquals(owner, _owner) && owner.SelectedSummary?.Id == _channel &&
               ReferenceEquals(ItemsSource, owner.Messages);
    }

    private static double? Y(Control control, Visual relative)
    {
        return control.TransformToVisual(relative)?.Transform(default).Y;
    }

    private static bool TryGetVisibleTop(Control control, ScrollViewer viewport, double viewportHeight, out double top)
    {
        var height = control.Bounds.Height;
        if (height > 0 && Y(control, viewport) is { } y && y + height > 0 && y < viewportHeight)
        {
            top = y;
            return true;
        }

        top = 0;
        return false;
    }

    private static bool Intersects(Control control, Window window)
    {
        return control.TranslatePoint(default, window) is { } origin &&
               new Rect(origin, control.Bounds.Size).Intersects(new Rect(window.ClientSize));
    }

    private enum Mode
    {
        Tail,
        Reading
    }

    private sealed record Anchor(
        Guid MessageId,
        double ViewportY,
        Guid? FileId = null,
        Guid? AttachmentId = null,
        long Sequence = 0,
        int Attempts = 0,
        bool IsUnreadBoundary = false);

    private sealed record Position(Anchor? Anchor, double Offset, bool Tail);
}
