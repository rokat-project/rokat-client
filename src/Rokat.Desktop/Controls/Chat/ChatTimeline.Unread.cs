using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Keeps an exact unread boundary for the current reading session and reuses the history jump button.</summary>
public sealed partial class ChatTimeline
{
    public static readonly DirectProperty<ChatTimeline, TextValue> HistoryJumpLabelProperty =
        AvaloniaProperty.RegisterDirect<ChatTimeline, TextValue>(nameof(HistoryJumpLabel), control => control.HistoryJumpLabel);

    private TextValue _historyJumpLabel = TextValue.Resource("ChatJumpToLatest");
    private long? _unreadSequence;
    private bool _capturedUnread;
    private long _lastLoadedSequence;
    private bool _jumpToUnread;
    private ChatMessageItem? UnreadRow { get; set; }
    public TextValue HistoryJumpLabel => _historyJumpLabel;

    private void ClearUnreadBoundary()
    {
        _capturedUnread = false;
        _unreadSequence = null;
        _lastLoadedSequence = 0;
        SetUnreadRow(null);
    }

    private void RefreshUnreadBoundary(bool capture = false)
    {
        if (_owner?.SelectedSummary?.Id != _channel || _owner?.SelectedSummary?.CanRead != true) return;
        if (!_capturedUnread && (capture || _mode == Mode.Reading) && _channel is { } channel &&
            _owner.GetFirstUnreadSequence(channel) is { } sequence)
        {
            _unreadSequence = sequence;
            _capturedUnread = true;
        }

        var row = _unreadSequence is { } target
            ? _owner.Messages.FirstOrDefault(item => item.Message.ChannelId == _channel && item.Message.Sequence == target)
            : null;
        if (row is { IsDeleted: true } or { IsOwn: true })
        {
            _unreadSequence = null;
            _capturedUnread = false;
            row = null;
        }

        _lastLoadedSequence = row is null && _unreadSequence.HasValue
            ? _owner.Messages.LastOrDefault(item => item.Message.ChannelId == _channel && item.Message.Sequence > 0)
                ?.Message.Sequence ?? 0
            : 0;
        SetUnreadRow(row);
    }

    private void SetUnreadRow(ChatMessageItem? row)
    {
        if (ReferenceEquals(UnreadRow, row)) return;
        CaptureAnchor();
        if (UnreadRow is { } previous) previous.ShowUnreadBoundary = false;
        UnreadRow = row;
        row?.ShowUnreadBoundary = true;
    }

    private void RefreshHistoryJumpLabel(bool jump)
    {
        if (_jumpToUnread == jump) return;
        _jumpToUnread = jump;
        SetAndRaise(HistoryJumpLabelProperty, ref _historyJumpLabel,
            TextValue.Resource(jump ? "ChatJumpToUnread" : "ChatJumpToLatest"));
    }

    private bool IsUnreadBelowViewport()
    {
        if (_unreadSequence is not { } sequence || _viewport is not { } viewport || _owner is not { } owner)
            return false;
        switch (UnreadRow)
        {
            case { } target when Items.IndexOf(target) is >= 0 and var index &&
                                 ContainerFromIndex(index) is { } row &&
                                 FindUnreadMarker(row) is { IsArrangeValid: true } marker &&
                                 Y(marker, viewport) is { } top:
                return top >= viewport.Viewport.Height;
            case null when !owner.HasNewerHistory || _lastLoadedSequence <= 0 || sequence <= _lastLoadedSequence:
                return false;
        }

        var visible = GetRealizedContainers()
            .Where(control => control.DataContext is ChatMessageItem item && item.Message.ChannelId == _channel &&
                              TryGetVisibleTop(control, viewport, viewport.Viewport.Height, out _))
            .Select(control => ((ChatMessageItem)control.DataContext!).Message.Sequence);
        var last = visible.DefaultIfEmpty().Max();
        return last > 0 && last < sequence;
    }

    private static TextBlock? FindUnreadMarker(Control row) =>
        row.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(text => text.Classes.Contains("unreadMarker"));

    internal async Task JumpToUnreadOrLatestAsync()
    {
        if (!_jumpToUnread || _unreadSequence is not { } sequence || _owner is not { } owner ||
            _channel is not { } channel || _viewport is not { } viewport)
        {
            FollowLatest();
            return;
        }

        viewport.StopScrolling();
        BeginUserScroll(true);
        var generation = _generation;
        if (UnreadRow is null)
        {
            _historyPositionReady = false;
            SetPositioning(true);
            RefreshReadingHistory();
            var source = _positionRequest = new CancellationTokenSource();
            var token = source.Token;
            try
            {
                await owner.RestoreUnreadHistoryPositionAsync(channel, sequence, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                ReportViewportFailure(exception);
            }
            finally
            {
                if (ReferenceEquals(_positionRequest, source))
                {
                    _positionRequest = null;
                    source.Dispose();
                }
            }

            if (token.IsCancellationRequested || generation != _generation || !ReferenceEquals(owner, _owner) ||
                owner.SelectedSummary?.Id != channel) return;
            _historyPositionReady = true;
            RefreshUnreadBoundary();
        }

        if (UnreadRow is not { } destination || destination.Message.Sequence != sequence)
        {
            _unreadSequence = null;
            SetPositioning(false);
            RefreshReadingHistory();
            return;
        }

        _restore = new Position(new Anchor(destination.Message.MessageId, 12, Sequence: sequence, IsUnreadBoundary: true),
            viewport.Offset.Y, false);
        SetPositioning(true);
        QueuePosition();
    }
}
