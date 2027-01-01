using Avalonia.Threading;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Schedules visible text presentation only when a clock or presence expiry needs an update.</summary>
public sealed partial class TextChatViewModel
{
    private readonly TransientRefreshClock _transientClock = new();
    private SemaphoreSlim TransientWake => _transientClock.Wake;
    private readonly HashSet<Models.Chat.PollCardItem> _visiblePolls = [];
    private readonly HashSet<Models.Chat.PollCardItem> _reportedPolls = [];
    private DateTimeOffset? _typingExpiresAt;
    private DateTimeOffset? _participantsExpireAt;

    internal void BeginVisiblePollReport()
    {
        _reportedPolls.Clear();
    }

    internal void ReportVisiblePoll(Models.Chat.PollCardItem? poll)
    {
        if (poll is not null) _reportedPolls.Add(poll);
    }

    internal void EndVisiblePollReport()
    {
        if (!_viewActive || _visiblePolls.SetEquals(_reportedPolls)) return;
        _visiblePolls.Clear();
        foreach (var poll in _reportedPolls)
        {
            _visiblePolls.Add(poll);
            poll.RefreshClock();
        }

        SignalTransientRefresh();
    }

    internal void NotifyPollClockChanged(Models.Chat.PollCardItem poll)
    {
        if (_viewActive && _visiblePolls.Contains(poll)) SignalTransientRefresh();
    }

    private void SignalTransientRefresh()
    {
        _transientClock.Signal(_lifetimeToken);
    }

    private async Task RefreshTransientStateAsync()
    {
        try
        {
            while (!_lifetimeToken.IsCancellationRequested)
            {
                var delay = await Dispatcher.UIThread.InvokeAsync(RefreshDueTransientPresentation,
                    DispatcherPriority.Default, _lifetimeToken);
                await TransientWake.WaitAsync(delay, _lifetimeToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
    }

    private TimeSpan RefreshDueTransientPresentation()
    {
        if (!_viewActive || _lifetimeToken.IsCancellationRequested) return Timeout.InfiniteTimeSpan;
        var now = _coordinator.ServerUtcNow;
        if (_typingExpiresAt <= now) RefreshTyping();
        if (_participantsExpireAt <= now) RefreshParticipantView();
        var next = TransientRefreshClock.Earliest(_typingExpiresAt, _participantsExpireAt);
        foreach (var poll in _visiblePolls.Where(poll => poll.NeedsClock))
        {
            poll.RefreshClock();
            if (poll.NeedsClock && (next is null || now.AddSeconds(1) < next)) next = now.AddSeconds(1);
        }

        // Expired entries have already been pruned. Avoid a busy loop for coarse clocks.
        return TransientRefreshClock.DelayUntil(now, next);
    }
}
