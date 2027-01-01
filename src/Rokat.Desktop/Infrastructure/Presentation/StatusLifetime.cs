using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia.Threading;

namespace Rokat.Desktop.Infrastructure.Presentation;

/// <summary>Distinguishes feedback on a user operation from messages and file transfer notifications.</summary>
public enum StatusCategory
{
    Technical,
    Ordinary
}

/// <summary>Shares a single monotonic deadline across presentations of one notification, including background transfers.</summary>
internal sealed class StatusLifetime : IDisposable
{
    internal const int MaximumVisible = 3;

    internal static TimeSpan DurationFor(StatusCategory category, bool isError = false) =>
        TimeSpan.FromSeconds(isError ? 10 : category == StatusCategory.Ordinary ? 5 : 3);

    // Event identity survives navigation and localization. Equal text from a later event has a new lifetime.
    private static readonly ConditionalWeakTable<object, StatusLifetime> Lifetimes = new();

    internal static StatusLifetime For(object key, bool error, StatusCategory category = StatusCategory.Technical) =>
        Lifetimes.GetOrAdd(key, static (_, duration) => new StatusLifetime(duration), DurationFor(category, error));

    /// <summary>Starts expiry at operation completion even when no view displays the result.</summary>
    internal static IDisposable Track(object eventKey, Action dismiss, bool isError = false,
        StatusCategory category = StatusCategory.Technical)
    {
        var clock = For(eventKey, isError, category);
        clock.Track(dismiss);
        return clock;
    }

    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    private IDisposable? _timeout;
    private int _pauseCount;
    private Action? _completed;
    private volatile bool _cancelled;

    internal StatusLifetime(TimeSpan duration)
    {
        Duration = duration;
        Schedule();
    }

    internal long StartedAt { get; } = Stopwatch.GetTimestamp();
    public TimeSpan Duration { get; }
    public TimeSpan Remaining => TimeSpan.FromTicks(Math.Max(0, Duration.Ticks - _elapsed.Elapsed.Ticks));
    public bool IsPaused => _pauseCount != 0;
    public bool IsDismissed { get; private set; }
    public bool IsCancelled => _cancelled;
    public event Action? Changed;

    public void Track(Action completed)
    {
        if (IsCancelled) return;
        if (IsDismissed) completed();
        else _completed = completed;
    }

    public void Pause()
    {
        if (IsDismissed || ++_pauseCount != 1) return;
        _elapsed.Stop();
        _timeout?.Dispose();
        _timeout = null;
        Changed?.Invoke();
    }

    public void Resume()
    {
        if (IsDismissed || _pauseCount == 0 || --_pauseCount != 0) return;
        _elapsed.Start();
        Schedule();
        Changed?.Invoke();
    }

    private void Schedule()
    {
        _timeout = DispatcherTimer.RunOnce(Dismiss, Remaining);
    }

    public void Dismiss() => Finish();

    public void Dispose()
    {
        if (IsDismissed) return;
        _cancelled = true;
        // A catalog can be torn down on a worker thread. Release UI subscriptions on their owner.
        if (Dispatcher.UIThread.CheckAccess()) Finish();
        else Dispatcher.UIThread.Post(Finish);
    }

    private void Finish()
    {
        if (IsDismissed) return;
        var completed = _completed;
        IsDismissed = true;
        _elapsed.Stop();
        _timeout?.Dispose();
        _timeout = null;
        _completed = null;
        Changed?.Invoke();
        Changed = null;
        if (!IsCancelled) completed?.Invoke();
    }
}
