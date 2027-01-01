using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Controls.Chat;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Handles direct-message actions and keeps the reader's place when the timeline changes.</summary>
public sealed partial class DirectMessagesView
{
    private ScrollViewer? _viewport;
    private readonly ChatTail _tail;
    private bool _followLatest;
    private bool _followQueued;
    private int _historyRevision;
    private DirectMessageRow? _previousTail;
    private bool _focusEditorOnLoad;

    private static void OnMessageContextRequested(object? sender, ContextRequestedEventArgs args)
    {
        if (args.Source is Control { DataContext: DirectMessageRow { CanChange: false } })
            args.Handled = true;
    }

    private static void OnMessageActions(object? sender, RoutedEventArgs _)
    {
        if (sender is Button button)
            button.GetVisualAncestors().OfType<Border>().FirstOrDefault(border => border.Classes.Contains("messageRow"))
                ?.ContextFlyout?.ShowAt(button);
    }

    private void OnEditorLoaded(object? sender, RoutedEventArgs _)
    {
        if (!_focusEditorOnLoad || sender is not TextBox editor) return;
        _focusEditorOnLoad = false;
        Dispatcher.UIThread.Post(() =>
        {
            if (!editor.IsEffectivelyVisible || !editor.IsAttachedToVisualTree() ||
                editor.DataContext is not DirectMessagesViewModel { IsEditing: true } owner || owner != _historyOwner) return;
            editor.Focus(NavigationMethod.Pointer);
            editor.CaretIndex = editor.Text?.Length ?? 0;
            editor.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private void ObserveViewport(ScrollViewer? viewport)
    {
        if (ReferenceEquals(_viewport, viewport)) return;
        if (_viewport is not null)
        {
            _viewport.ScrollChanged -= OnHistoryScrollChanged;
            var scroll = InertialScrolling.State(_viewport);
            scroll.WheelStarted -= BeginHistoryScroll;
            scroll.WheelFinished -= FinishHistoryScroll;
            scroll.StopScrolling();
            _tail.Cancel();
        }
        _viewport = viewport;
        if (viewport is not null)
        {
            viewport.ScrollChanged += OnHistoryScrollChanged;
            InertialScrolling.SetIsEnabled(viewport, true);
            var scroll = InertialScrolling.State(viewport);
            scroll.WheelStarted += BeginHistoryScroll;
            scroll.WheelFinished += FinishHistoryScroll;
        }
        HistoryJump.IsVisible = viewport is not null && !AtLatest(viewport);
    }

    private bool AtLatest(ScrollViewer viewport) => History.Items.Count == 0 || _tail.IsNearEnd(viewport);

    private void BeginHistoryScroll(bool up) => StopFollowing();

    private void FinishHistoryScroll(bool up)
    {
        // Native trackpad input changes the offset after the routed event. Wait for its layout,
        // and never promote an intermediate thumb position or virtualized rebase to user intent.
        var revision = _historyRevision;
        Dispatcher.UIThread.Post(() =>
        {
            if (revision != _historyRevision || _viewport is not { } viewport ||
                InertialScrolling.State(viewport).IsWheelScrolling || !History.IsEffectivelyVisible) return;
            var atLatest = AtLatest(viewport);
            _followLatest = (!up || ChatTail.MaxOffset(viewport) <= 0) && atLatest;
            HistoryJump.IsVisible = !atLatest;
            QueueFollowLatest();
        }, DispatcherPriority.Background);
    }

    private void StopFollowing()
    {
        _historyRevision++;
        _followLatest = false;
        _tail.Cancel();
    }

    private void ResetHistoryPosition()
    {
        if (_viewport is { } viewport) InertialScrolling.State(viewport).StopScrolling();
        StopFollowing();
        _openedTimeline = null;
    }

    private void ShowHistoryRow(DirectMessageRow row)
    {
        if (_viewport is { } scroll) InertialScrolling.State(scroll).StopScrolling();
        StopFollowing();
        History.ScrollIntoView(row);
        History.UpdateLayout();
        _followLatest = _viewport is { } viewport && AtLatest(viewport);
        HistoryJump.IsVisible = !_followLatest;
    }

    private void OnHistoryScrollChanged(object? sender, ScrollChangedEventArgs args)
    {
        if (args.Source != sender || _viewport is not { } viewport) return;
        HistoryJump.IsVisible = !_followLatest && !AtLatest(viewport);
        if (args.ExtentDelta.Y != 0 || args.ViewportDelta.Y != 0) QueueFollowLatest();
    }

    private void OnHistoryJumpClick(object? _, RoutedEventArgs args) => ScrollToLatest();

    private void OnMessageSubmitted()
    {
        if (!_followLatest && _historyOwner?.Selected?.Key == _openedTimeline && History.IsEffectivelyVisible)
            ScrollToLatest();
    }

    private void OnHistoryUpdated()
    {
        var previous = _previousTail;
        _previousTail = null;
        if (!_followLatest) return;
        if (previous is not null && _historyOwner is { Messages: [.., { IsOwn: true } last] } owner &&
            last != previous &&
            owner.Messages.Contains(previous) && UiMotion.IsEnabled && _viewport is { } viewport &&
            TopLevel.GetTopLevel(History) is Window window)
            _tail.Animate(window, viewport);
        else QueueFollowLatest();
    }

    private void ScrollToLatest()
    {
        if (_viewport is not { } viewport || _historyOwner is not { Messages.Count: > 0 }) return;
        InertialScrolling.State(viewport).StopScrolling();
        _historyRevision++;
        _followLatest = true;
        HistoryJump.IsVisible = false;
        _tail.Cancel();
        QueueFollowLatest();
    }

    private void QueueFollowLatest()
    {
        if (!_followLatest || _followQueued || _tail.IsAnimating) return;
        _followQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _followQueued = false;
            if (!_followLatest || _tail.IsAnimating || _viewport is not { } viewport ||
                _historyOwner is not { Selected: { } selection, Messages.Count: > 0 } owner ||
                selection.Key != _openedTimeline || !History.IsEffectivelyVisible ||
                TopLevel.GetTopLevel(History) is not Window window) return;

            // A layout pass can rebase the virtualized offset without any user scrolling.
            // Only explicit navigation ends following, even if the editor or viewport changes size.
            window.UpdateLayout();
            _tail.RealizeAppendedTail(window, viewport);
            if (_tail.Align(viewport)) return;
            History.ScrollIntoView(owner.Messages[^1]);
            window.UpdateLayout();
            if (!_tail.Align(viewport)) viewport.ScrollToEnd();
        }, DispatcherPriority.Loaded);
    }

    private void PreserveHistoryPosition()
    {
        if (_historyOwner is not { Selected: { } selection } owner || selection.Key != _openedTimeline ||
            _viewport is not { } viewport || !History.IsEffectivelyVisible) return;
        if (_followLatest)
        {
            if (_tail.IsAnimating || AtLatest(viewport))
                _previousTail = owner.Messages is [.., var last] ? last : null;
            return;
        }
        var revision = _historyRevision;
        var anchor = History.GetRealizedContainers()
            .Where(item => item.DataContext is DirectMessageRow && item.TranslatePoint(default, viewport) is { } point &&
                           point.Y + item.Bounds.Height > 0)
            .MinBy(item => item.Bounds.Y);
        var id = (anchor?.DataContext as DirectMessageRow)?.Id;
        var top = anchor?.TranslatePoint(default, viewport)?.Y;
        var offset = viewport.Offset;
        Dispatcher.UIThread.Post(() =>
        {
            if (revision != _historyRevision || _followLatest || _historyOwner != owner ||
                owner.Selected?.Key != selection.Key || _viewport != viewport ||
                !History.IsEffectivelyVisible || viewport.Offset != offset) return;
            if (top is not { } oldY || owner.Messages.FirstOrDefault(row => row.Id == id) is not { } target ||
                History.ContainerFromItem(target)?.TranslatePoint(default, viewport) is not { } point) return;
            viewport.Offset = new Vector(offset.X, offset.Y + point.Y - oldY);
        }, DispatcherPriority.Loaded);
    }
}
