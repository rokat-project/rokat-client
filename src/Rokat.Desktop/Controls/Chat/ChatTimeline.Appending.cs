using Rokat.Desktop.Infrastructure.Animation;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Reveals a newly sent tail row by scrolling its measured height into view without moving history twice.</summary>
public sealed partial class ChatTimeline
{
    private readonly ChatTail _tail;
    private Models.Chat.ChatMessageItem? _appendPreviousTail;

    private void CaptureAppendTail()
    {
        _appendPreviousTail = UiMotion.IsEnabled && !IsPositioning && _mode == Mode.Tail &&
                              _viewport is not null && _owner is { HasNewerHistory: false }
            ? _owner.Messages.LastOrDefault()
            : null;
    }

    private void AnimateOutgoingAppend()
    {
        var previous = _appendPreviousTail;
        _appendPreviousTail = null;
        if (previous is null || _owner?.Messages.LastOrDefault() is not { IsOutgoing: true } tail ||
            ReferenceEquals(previous, tail) || !_owner.Messages.Contains(previous) || !UiMotion.IsEnabled ||
            _window is null || _viewport is null) return;
        _tail.Animate(_window, _viewport);
    }

    private void CancelAppend()
    {
        _tail.Cancel();
        _appendPreviousTail = null;
    }
}
