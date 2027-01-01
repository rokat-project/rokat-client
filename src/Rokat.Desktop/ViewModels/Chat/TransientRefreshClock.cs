namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Coalesces wake signals and computes bounded waits for transient presentation expiry.</summary>
internal sealed class TransientRefreshClock
{
    public SemaphoreSlim Wake { get; } = new(0, 1);

    public void Signal(CancellationToken lifetime)
    {
        if (lifetime.IsCancellationRequested || Wake.CurrentCount != 0) return;
        try { Wake.Release(); }
        catch (SemaphoreFullException) { }
    }

    public static DateTimeOffset? Earliest(DateTimeOffset? first, DateTimeOffset? second) =>
        first is null ? second : second is null || first <= second ? first : second;

    public static TimeSpan DelayUntil(DateTimeOffset now, DateTimeOffset? next) =>
        next is { } scheduled
            ? TimeSpan.FromMilliseconds(Math.Clamp((scheduled - now).TotalMilliseconds, 1, int.MaxValue))
            : Timeout.InfiniteTimeSpan;
}
