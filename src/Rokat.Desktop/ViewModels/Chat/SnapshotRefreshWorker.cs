using Avalonia.Threading;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Coalesces snapshot refreshes and rejects obsolete responses while owning cancellation, retries and cleanup.</summary>
internal sealed class SnapshotRefreshWorker<TSnapshot>(
    Func<string, CancellationToken, Task<TSnapshot>> fetch,
    Func<string, bool> canApply,
    Action<TSnapshot> apply,
    Action<Exception> failed,
    TimeSpan? checkInterval = null,
    Func<string, CancellationToken, Task<TSnapshot?>>? check = null) where TSnapshot : class
{
    private readonly Lock _gate = new();
    private readonly HashSet<Owner> _owners = [];
    private Owner? _owner;
    private long _revision;
    private bool _stopped;

    public void Start(string accessToken, CancellationToken lifetime)
    {
        lock (_gate)
        {
            if (_stopped || _owner is not null || lifetime.IsCancellationRequested) return;
            var owner = new Owner(accessToken, lifetime);
            _owner = owner;
            _owners.Add(owner);
            owner.Completion = RefreshAsync(owner);
        }
    }

    public void RequestRefresh()
    {
        lock (_gate)
        {
            _revision++;
            if (_owner is { RefreshSignal.CurrentCount: 0 } owner) owner.RefreshSignal.Release();
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            _owner?.Cancellation.Cancel();
            _owner = null;
        }
    }

    public async Task StopAsync()
    {
        Task[] pending;
        lock (_gate)
        {
            _stopped = true;
            _owner = null;
            foreach (var owner in _owners) owner.Cancellation.Cancel();
            pending = [.. _owners.Select(owner => owner.Completion)];
        }

        await Task.WhenAll(pending).ConfigureAwait(false);
    }

    private bool IsCurrent(Owner owner, long revision)
    {
        lock (_gate)
        {
            return !owner.Token.IsCancellationRequested && ReferenceEquals(_owner, owner) &&
                   revision == _revision && canApply(owner.AccessToken);
        }
    }

    private async Task RefreshAsync(Owner owner)
    {
        var failures = 0;
        var checkOnly = false;
        try
        {
            while (true)
            {
                owner.Token.ThrowIfCancellationRequested();
                long revision;
                lock (_gate)
                {
                    revision = _revision;
                }

                try
                {
                    var snapshot = checkOnly && check is not null
                        ? await check(owner.AccessToken, owner.Token).ConfigureAwait(false)
                        : await fetch(owner.AccessToken, owner.Token).ConfigureAwait(false);
                    if (snapshot is not null)
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            if (IsCurrent(owner, revision)) apply(snapshot);
                        }, DispatcherPriority.Default, owner.Token);
                    failures = 0;
                }
                catch (OperationCanceledException) when (owner.Token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    failures = Math.Min(failures + 1, 4);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (IsCurrent(owner, revision)) failed(exception);
                    }, DispatcherPriority.Default, owner.Token);
                }

                var requested = await owner.RefreshSignal.WaitAsync(failures == 0
                        ? checkInterval ?? Timeout.InfiniteTimeSpan
                        : TimeSpan.FromSeconds(Math.Min(30, 5 * (1 << (failures - 1)))), owner.Token)
                    .ConfigureAwait(false);
                checkOnly = !requested && failures == 0;
            }
        }
        catch (OperationCanceledException) when (owner.Token.IsCancellationRequested)
        {
        }
        finally
        {
            lock (_gate)
            {
                _owners.Remove(owner);
                if (ReferenceEquals(_owner, owner)) _owner = null;
                owner.RefreshSignal.Dispose();
                owner.Cancellation.Dispose();
            }
        }
    }

    /// <summary>Pins one credential and cancellation scope until all work using its refresh signal has finished.</summary>
    private sealed class Owner
    {
        public Owner(string accessToken, CancellationToken lifetime)
        {
            AccessToken = accessToken;
            Cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            Token = Cancellation.Token;
        }

        public string AccessToken { get; }
        public CancellationTokenSource Cancellation { get; }
        public CancellationToken Token { get; }
        public SemaphoreSlim RefreshSignal { get; } = new(0, 1);
        public Task Completion { get; set; } = Task.CompletedTask;
    }
}
