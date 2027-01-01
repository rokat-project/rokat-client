namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Tracks outstanding channel loads and owns the retirement of their cancellation sources.</summary>
internal sealed class ChannelFeatureLoads
{
    private readonly BackgroundOperationScope _operations = new();
    private readonly HashSet<CancellationTokenSource> _sources = [];
    private CancellationTokenSource? _current;
    public CancellationToken Token { get; private set; }

    public void Start(Func<Task> load, CancellationToken lifetime, Action<Exception> report) =>
        _operations.Start(load, lifetime, report);

    public async Task StopAsync()
    {
        try { await _operations.DrainAsync().ConfigureAwait(false); }
        finally
        {
            lock (_operations.Gate)
            {
                _current?.Dispose();
                _current = null;
            }
        }
    }

    public void Cancel()
    {
        lock (_operations.Gate) _current?.Cancel();
    }

    public CancellationTokenSource Begin(CancellationToken lifetime)
    {
        lock (_operations.Gate)
        {
            _current?.Cancel();
            if (_current is { } previous && !_sources.Contains(previous)) previous.Dispose();
            var source = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            _sources.Add(source);
            _current = source;
            Token = source.Token;
            return source;
        }
    }

    public bool IsCurrent(CancellationTokenSource source)
    {
        lock (_operations.Gate) return ReferenceEquals(_current, source);
    }

    public void Release(CancellationTokenSource source)
    {
        lock (_operations.Gate)
        {
            _sources.Remove(source);
            // The current selection token is also used by pins, polls and navigation after loading ends.
            if (!ReferenceEquals(_current, source)) source.Dispose();
        }
    }
}
