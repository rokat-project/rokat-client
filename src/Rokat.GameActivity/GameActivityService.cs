using Rokat.GameActivity.Catalog;
using Rokat.GameActivity.Rpc;

namespace Rokat.GameActivity;

/// <summary>Combines local process detection and game RPC sessions without exposing process paths to consumers of activity.</summary>
public sealed class GameActivityService : IRunningGameSource, IAsyncDisposable
{
    private readonly IGameProcessScanner _scanner;
    private readonly GameActivityOptions _options;
    private readonly Lock _gate = new();
    private readonly Lock _notificationGate = new();
    private readonly Dictionary<string, RpcActivity> _rpc = [];
    private readonly GameActivitySelection _selection = new();
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _scanTask;
    private readonly GameCatalogStore _catalogStore;
    private GameCatalog _catalog = new([]);
    private RpcActivityReceiver? _receiver;
    private IReadOnlyList<GameProcessSnapshot> _processes = [];
    private IReadOnlyList<RunningGameSnapshot> _runningGames = [];
    private GameActivitySnapshot? _current;
    private int _started;
    private int _disposed;
    private long _processScanVersion;

    public GameActivityService(IGameProcessScanner scanner, ManualGameMappings? mappings = null,
        GameActivityOptions? options = null,
        GameCatalogStore? catalogStore = null)
    {
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        Mappings = mappings ?? new ManualGameMappings();
        _catalogStore = catalogStore ?? new GameCatalogStore();
        _options = options ?? new GameActivityOptions();
        if (_options.ScanInterval < TimeSpan.FromMilliseconds(250) ||
            _options.ScanInterval > TimeSpan.FromMinutes(1) ||
            _options.MaxConnections is < 1 or > 128 || _options.MaxPayloadBytes is < 1024 or > 1048576 ||
            _options.FirstTcpPort is < 1024 or > 65535 || _options.LastTcpPort < _options.FirstTcpPort ||
            _options.LastTcpPort > 65535)
            throw new ArgumentOutOfRangeException(nameof(options));
    }

    private ManualGameMappings Mappings { get; }

    public GameActivitySnapshot? CurrentActivity
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public IReadOnlyList<GameProcessSnapshot> RunningProcesses
    {
        get
        {
            lock (_gate)
            {
                return _processes;
            }
        }
    }

    public IReadOnlyList<RunningGameSnapshot> RunningGames
    {
        get
        {
            lock (_gate)
            {
                return _runningGames;
            }
        }
    }

    public bool IsCurrentProcess(RunningGameProcess process) =>
        process.StartedAt is { } startedAt && _scanner.IsCurrentProcess(process.ProcessId, startedAt);

    public event EventHandler? CurrentActivityChanged;
    public event EventHandler? RunningGamesChanged;
    public event Action<Exception>? ProcessScanFailed;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_shutdown.IsCancellationRequested, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _started, 1) != 0) return Task.CompletedTask;
        if (_options.EnableRpc)
        {
            _receiver = new RpcActivityReceiver(_options, OnRpcActivity);
            _receiver.Start(_shutdown.Token);
        }

        _scanTask = Task.Run(async () =>
        {
            try
            {
                Volatile.Write(ref _catalog, await _catalogStore.LoadAsync(_shutdown.Token).ConfigureAwait(false));
                await ScanLoopAsync(_shutdown.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
            {
            }
        }, CancellationToken.None);
        return Task.CompletedTask;
    }

    public void UpdateManualGames(IEnumerable<ManualGameMapping> entries)
    {
        Mappings.Replace(entries);
        Recompute();
    }

    private async Task ScanLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_options.ScanInterval);
        var failureReported = false;
        try
        {
            do
            {
                try
                {
                    HashSet<int> rpcProcessIds;
                    lock (_gate)
                        rpcProcessIds = [.. _rpc.Values.Where(activity => activity.ProcessId is > 0)
                            .Select(activity => activity.ProcessId!.Value)];
                    var catalog = Volatile.Read(ref _catalog);
                    var scanned = await _scanner.ScanAsync((processId, executableName) =>
                        rpcProcessIds.Contains(processId) || catalog.ContainsExecutable(executableName) ||
                        Mappings.ContainsExecutable(executableName), cancellationToken).ConfigureAwait(false);
                    lock (_gate)
                    {
                        var currentProcesses = Array.AsReadOnly([.. scanned.Take(8192)]);
                        if (_rpc.Values.Any(activity => activity.ProcessId is > 0))
                        {
                            var previous = _processes.ToDictionary(process => process.ProcessId);
                            var alive = currentProcesses.ToDictionary(process => process.ProcessId);
                            foreach (var pair in _rpc.ToArray())
                            {
                                if (pair.Value.ProcessId is not > 0) continue;
                                var pid = pair.Value.ProcessId.Value;
                                if (!alive.TryGetValue(pid, out var process) ||
                                    (previous.TryGetValue(pid, out var old) && old.StartedAt is { } previousStartedAt &&
                                     previousStartedAt != process.StartedAt) ||
                                    (process.StartedAt is { } creation && creation > pair.Value.UpdatedAt))
                                    _rpc.Remove(pair.Key);
                            }
                        }

                        _processes = currentProcesses;
                        _processScanVersion++;
                    }

                    Recompute();
                    failureReported = false;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
                {
                    if (!failureReported)
                    {
                        failureReported = true;
                        try { ProcessScanFailed?.Invoke(ex); }
                        catch (Exception error) when (error is not OutOfMemoryException and not StackOverflowException)
                        {
                            // Reporting must not stop process detection or RPC reception.
                        }
                    }
                    // A denied process or unavailable scanner must not stop RPC reception.
                    // An old scan is not evidence that a game is still running.
                    lock (_gate)
                    {
                        _processes = [];
                    }

                    Recompute();
                }
            } while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void OnRpcActivity(string connection, RpcActivity? activity)
    {
        lock (_gate)
        {
            if (activity is null) _rpc.Remove(connection);
            else if (_rpc.ContainsKey(connection) || _rpc.Count < _options.MaxConnections * 2)
                _rpc[connection] = activity;
        }

        Recompute();
    }

    private void Recompute()
    {
        GameActivitySnapshot? changed = null;
        var activityChanged = false;
        var runningGamesChanged = false;
        lock (_gate)
        {
            var (selected, runningGames) = _selection.Select(_processes, _rpc.Values, Mappings,
                Volatile.Read(ref _catalog), _processScanVersion, DateTimeOffset.UtcNow);
            if (!SameRunningGames(_runningGames, runningGames))
            {
                _runningGames = runningGames;
                runningGamesChanged = true;
            }
            if (selected != _current)
            {
                _current = changed = selected;
                activityChanged = true;
            }
        }

        if (!activityChanged && !runningGamesChanged) return;
        lock (_notificationGate)
        {
            if (runningGamesChanged) RunningGamesChanged?.Invoke(this, EventArgs.Empty);
            if (!activityChanged) return;
            lock (_gate)
            {
                if (changed != _current) return;
            }

            CurrentActivityChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static bool SameRunningGames(IReadOnlyList<RunningGameSnapshot> previous,
        IReadOnlyList<RunningGameSnapshot> current)
    {
        if (previous.Count != current.Count) return false;
        for (var index = 0; index < previous.Count; index++)
        {
            var before = previous[index];
            var after = current[index];
            if (before.ApplicationId != after.ApplicationId || before.Name != after.Name ||
                before.OverlayEnabledByDefault != after.OverlayEnabledByDefault ||
                !before.Processes.SequenceEqual(after.Processes)) return false;
        }

        return true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _shutdown.CancelAsync().ConfigureAwait(false);
        if (_receiver is not null) await _receiver.DisposeAsync().ConfigureAwait(false);
        if (_scanTask is not null) await _scanTask.ConfigureAwait(false);
        lock (_gate)
        {
            _rpc.Clear();
            _processes = [];
        }

        Recompute();
        _shutdown.Dispose();
    }
}

internal sealed record RpcActivity(
    string ApplicationId,
    int? ProcessId,
    string? Name,
    DateTimeOffset? StartedAt,
    string? Details,
    string? State,
    DateTimeOffset UpdatedAt);
