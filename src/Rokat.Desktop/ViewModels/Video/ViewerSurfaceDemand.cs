using Avalonia.Threading;
using Rokat.Media;

namespace Rokat.Desktop.ViewModels.Video;

/// <summary>Aggregates visible viewer sizes and coalesces changes before updating playback demand.</summary>
internal sealed class ViewerSurfaceDemand : IDisposable
{
    private readonly Dictionary<long, MediaVideoDisplaySize> _surfaces = [];
    private DispatcherTimer? _timer;
    private readonly Lock _sync = new();
    private MediaVideoDisplaySize? _size;

    public MediaVideoDisplaySize? Size
    {
        get { lock (_sync) return _size; }
    }

    public void Report(long id, MediaVideoDisplaySize? size, Action changed)
    {
        if (size is { Width: > 0, Height: > 0 } valid)
        {
            if (_surfaces.TryGetValue(id, out var previous) && previous == valid) return;
            _surfaces[id] = valid;
        }
        else if (!_surfaces.Remove(id)) return;

        MediaVideoDisplaySize? next = _surfaces.Count == 0 ? null
            : _surfaces.Values.MaxBy(item => (long)item.Width * item.Height);
        lock (_sync)
        {
            if (_size == next) return;
            _size = next;
        }
        _timer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) =>
        {
            _timer!.Stop();
            changed();
        });
        if (!_timer.IsEnabled) _timer.Start();
    }

    public void Dispose()
    {
        _timer?.Stop();
        _surfaces.Clear();
    }
}
