using Rokat.Client.Core.Files;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Services.Preferences;

namespace Rokat.Desktop.Services.Cache;

/// <summary>Owns shared client memory, disk storage, background loads and one coordinated reset for disposable data.</summary>
public sealed partial class ClientCache
{
    private const long MaximumMemoryBytes = 256L * 1024 * 1024;
    private const long PerformanceMemoryBytes = MaximumMemoryBytes / 2;
    private const int MaximumPendingLoads = 64;

    private static readonly Lazy<ClientCache> SharedInstance = new(() => new ClientCache(DesktopDataDirectory.Root,
        DesktopShellPreferences.Load().PerformanceModeEnabled));

    public static ClientCache Shared => SharedInstance.Value;

    private readonly object _gate = new();
    private readonly Dictionary<string, MemoryEntry> _memory = [];
    private readonly Dictionary<string, PendingLoad> _pending = [];
    private readonly HashSet<Task> _loads = [];
    private readonly HashSet<Task> _retirements = [];
    private readonly HashSet<Participant> _participants = [];
    private readonly SemaphoreSlim _networkSlots = new(4, 4);
    private readonly SemaphoreSlim _decodeGate = new(1, 1);
    private readonly SemaphoreSlim _admissionGate = new(1, 1);
    private readonly SemaphoreSlim _clearGate = new(1, 1);
    private readonly ImageFileCache _files;
    private readonly string _cacheDirectory;
    private CancellationTokenSource _lifetime = new();
    private long _memoryBytes, _touch;
    private long _memoryLimitBytes;
    private Task? _memoryTrim;
    private bool _clearing;

    public ClientCache(string dataDirectory, bool performanceMode = false)
    {
        _memoryLimitBytes = performanceMode ? PerformanceMemoryBytes : MaximumMemoryBytes;
        _cacheDirectory = Path.GetFullPath(Path.Combine(dataDirectory, "Cache"));
        _files = new ImageFileCache(Path.Combine(_cacheDirectory, "images"));
    }

    public bool IsClearing
    {
        get
        {
            lock (_gate)
            {
                return _clearing;
            }
        }
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        return _files.InitializeAsync(cancellationToken);
    }

    public event Action? Clearing;
    public event Action? Cleared;

    public IDisposable Register(Func<Task> reset, Action resume)
    {
        var participant = new Participant(this, reset, resume);
        lock (_gate)
        {
            _participants.Add(participant);
        }

        return participant;
    }

    public async Task ClearAsync()
    {
        await _clearGate.WaitAsync();
        CancellationTokenSource previous;
        Participant[] participants;
        lock (_gate)
        {
            _clearing = true;
            previous = _lifetime;
            _lifetime = new CancellationTokenSource();
            participants = [.. _participants];
        }

        List<Exception> failures = [];
        try
        {
            await previous.CancelAsync();
            InvokeHandlers(Clearing, failures);
            foreach (var participant in participants)
                if (participant.Active)
                    try
                    {
                        await participant.Reset();
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        failures.Add(exception);
                    }

            Task[] loads;
            lock (_gate)
            {
                loads = [.. _loads];
            }

            foreach (var load in loads)
                try
                {
                    await load;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    /* Retired loads cannot publish into a new lifetime. */
                }

            Task? trimming;
            lock (_gate)
            {
                trimming = _memoryTrim;
            }

            if (trimming is not null)
                try
                {
                    await trimming;
                }
                catch (OperationCanceledException)
                {
                    /* Reset supersedes a live budget adjustment. */
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    failures.Add(exception);
                }

            await _decodeGate.WaitAsync(CancellationToken.None);
            _decodeGate.Release();
            MemoryEntry[] entries;
            lock (_gate)
            {
                entries = [.. _memory.Values];
                _memory.Clear();
                _pending.Clear();
            }

            foreach (var entry in entries)
                try
                {
                    await Retire(entry);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    failures.Add(exception);
                }

            Task[] retiring;
            lock (_gate)
            {
                retiring = [.. _retirements];
            }

            foreach (var retirement in retiring)
                try
                {
                    await retirement;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    failures.Add(exception);
                }

            try
            {
                await _files.ClearAsync();
                await Task.Run(ClearDirectory, CancellationToken.None);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                failures.Add(exception);
            }
        }
        finally
        {
            previous.Dispose();
            lock (_gate)
            {
                _clearing = false;
            }

            foreach (var participant in participants)
                if (participant.Active)
                    try
                    {
                        participant.Resume();
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        failures.Add(exception);
                    }

            InvokeHandlers(Cleared, failures);
            _clearGate.Release();
        }

        if (failures.Count > 0) throw new AggregateException("Some client caches could not be cleared.", failures);
    }

    private CancellationToken LifetimeToken()
    {
        lock (_gate)
        {
            return _clearing
                ? throw new OperationCanceledException("The client cache is being cleared.")
                : _lifetime.Token;
        }
    }

    private T? Find<T>(string id) where T : class
    {
        lock (_gate)
        {
            if (_clearing) throw new OperationCanceledException("The client cache is being cleared.");
            if (!_memory.TryGetValue(id, out var entry)) return null;
            entry.Touch = ++_touch;
            return (T)entry.Value;
        }
    }

    private void Publish(string id, object value, Func<bool> canEvict, Func<Task> release, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_clearing) throw new OperationCanceledException(token);
            _memory.Add(id, new MemoryEntry(value, ++_touch, canEvict, release));
        }
    }

    private async Task<Reservation> ReserveAsync(long bytes, CancellationToken token)
    {
        if (bytes <= 0) throw new CacheBudgetException();
        await _admissionGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            while (true)
            {
                MemoryEntry candidate;
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (_clearing) throw new OperationCanceledException(token);
                    if (bytes > _memoryLimitBytes) throw new CacheBudgetException();
                    if (_memoryBytes + bytes <= _memoryLimitBytes)
                    {
                        _memoryBytes += bytes;
                        return new Reservation(this, bytes);
                    }

                    var oldest = _memory.Where(pair => pair.Value.CanEvict()).MinBy(pair => pair.Value.Touch);
                    candidate = oldest.Value ?? throw new CacheBudgetException();
                    _memory.Remove(oldest.Key);
                }

                await Retire(candidate).WaitAsync(token).ConfigureAwait(false);
            }
        }
        finally
        {
            _admissionGate.Release();
        }
    }

    private void Remove(string id)
    {
        MemoryEntry? entry;
        lock (_gate)
        {
            _memory.Remove(id, out entry);
        }

        if (entry is not null) _ = Retire(entry);
    }

    private Task Retire(MemoryEntry entry)
    {
        var task = entry.Release();
        lock (_gate)
        {
            _retirements.Add(task);
        }

        _ = task.ContinueWith(completed =>
        {
            _ = completed.Exception;
            lock (_gate)
            {
                _retirements.Remove(completed);
            }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    private async Task<T> LoadSharedAsync<T>(string id, Func<CancellationToken, Task<T>> load, CancellationToken token)
    {
        PendingLoad pending;
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_clearing) throw new OperationCanceledException("The client cache is being cleared.");
            if (!_pending.TryGetValue(id, out pending!))
            {
                if (_pending.Count >= MaximumPendingLoads)
                    throw new InvalidOperationException("The background cache queue is full.");
                pending = new PendingLoad(CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token));
                _pending.Add(id, pending);
                var owner = pending;
                pending.Operation = Task.Run(async () =>
                {
                    await _networkSlots.WaitAsync(owner.Cancellation.Token).ConfigureAwait(false);
                    try
                    {
                        return (object?)await load(owner.Cancellation.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        _networkSlots.Release();
                    }
                }, owner.Cancellation.Token);
                _loads.Add(pending.Operation);
                _ = pending.Operation.ContinueWith(completed =>
                {
                    _ = completed.Exception;
                    lock (_gate)
                    {
                        _loads.Remove(completed);
                    }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            pending.Waiters++;
        }

        try
        {
            var result = (T)(await pending.Operation.WaitAsync(token).ConfigureAwait(false))!;
            token.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            lock (_gate)
            {
                if (--pending.Waiters == 0)
                {
                    if (ReferenceEquals(_pending.GetValueOrDefault(id), pending)) _pending.Remove(id);
                    pending.Cancellation.Cancel();
                    _ = pending.Operation.ContinueWith(_ => pending.Cancellation.Dispose(), CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
        }
    }

    private void ClearDirectory()
    {
        var path = Path.GetFullPath(_cacheDirectory);
        if (Path.GetFileName(path) != "Cache" || Path.GetDirectoryName(path) is null)
            throw new IOException("The cache directory is outside the client data directory.");
        if (!Directory.Exists(path)) return;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The cache directory must not be a symbolic link.");
        Directory.Delete(path, true);
    }

    private static void InvokeHandlers(Action? handlers, List<Exception> failures)
    {
        foreach (var handler in handlers?.GetInvocationList() ?? [])
            try
            {
                ((Action)handler)();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                failures.Add(exception);
            }
    }

    private sealed class MemoryEntry(object value, long touch, Func<bool> canEvict, Func<Task> release)
    {
        public object Value { get; } = value;
        public long Touch { get; set; } = touch;
        public Func<bool> CanEvict { get; } = canEvict;
        public Func<Task> Release { get; } = release;
    }

    /// <summary>Charges resources until their actual owner releases them, including images still held by active leases.</summary>
    private sealed class Reservation(ClientCache cache, long bytes) : IDisposable
    {
        private ClientCache? _owner = cache;
        private long _bytes = bytes;

        public void ShrinkTo(long bytesToKeep)
        {
            var owner = _owner ?? throw new ObjectDisposedException(nameof(Reservation));
            lock (owner._gate)
            {
                if (bytesToKeep < 0 || bytesToKeep > _bytes) throw new ArgumentOutOfRangeException(nameof(bytesToKeep));
                owner._memoryBytes -= _bytes - bytesToKeep;
                _bytes = bytesToKeep;
            }
        }

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null) return;

            lock (owner._gate)
            {
                owner._memoryBytes -= _bytes;
            }
        }
    }

    /// <summary>Reports admission failure while the shared memory budget is held by active consumers.</summary>
    private sealed class CacheBudgetException() : Exception("The client cache memory budget is currently in use.");

    /// <summary>Keeps one equally authorized background load alive until its final consumer leaves.</summary>
    private sealed class PendingLoad(CancellationTokenSource cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;
        public Task<object?> Operation { get; set; } = null!;
        public int Waiters { get; set; }
    }

    /// <summary>Registers disposable snapshots with cache reset without moving their business state into cache storage.</summary>
    private sealed class Participant(ClientCache cache, Func<Task> reset, Action resume) : IDisposable
    {
        public bool Active { get; private set; } = true;
        public Func<Task> Reset { get; } = reset;
        public Action Resume { get; } = resume;

        public void Dispose()
        {
            lock (cache._gate)
            {
                Active = false;
                cache._participants.Remove(this);
            }
        }
    }
}
