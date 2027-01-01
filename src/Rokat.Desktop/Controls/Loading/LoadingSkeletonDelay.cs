using Avalonia.Threading;

namespace Rokat.Desktop.Controls.Loading;

/// <summary>Delays the presentation of one pending skeleton on the UI thread.</summary>
internal sealed class LoadingSkeletonDelay(Action elapsed)
{
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromMilliseconds(150);

    private IDisposable? _timer;

    public bool HasElapsed { get; private set; }

    public bool Update(bool pending, TimeSpan duration)
    {
        if (!pending) Reset();
        else if (duration <= TimeSpan.Zero) HasElapsed = true;
        else if (!HasElapsed && _timer is null)
            _timer = DispatcherTimer.RunOnce(Complete, duration, DispatcherPriority.Background);
        return HasElapsed;
    }

    public void Reset()
    {
        _timer?.Dispose();
        _timer = null;
        HasElapsed = false;
    }

    private void Complete()
    {
        _timer = null;
        HasElapsed = true;
        elapsed();
    }
}
