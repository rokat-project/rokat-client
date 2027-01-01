namespace Rokat.Client.Core.Connections;

/// <summary>Serializes keyed operations and retains their invalidation revision only while holders or waiters exist.</summary>
public sealed class KeyedOperationGate<TKey> where TKey : notnull
{
    private readonly Lock _gate = new();
    private readonly Dictionary<TKey, Entry> _entries = [];

    public async Task<IDisposable> EnterAsync(TKey key, CancellationToken cancellationToken)
    {
        Entry entry;
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_entries.TryGetValue(key, out entry!)) _entries.Add(key, entry = new Entry());
            entry.References++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new Lease(this, key, entry);
        }
        catch
        {
            Release(key, entry, false);
            throw;
        }
    }

    public long ReadRevision(TKey key)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(key, out var entry) ? entry.Revision : 0;
        }
    }

    public void AdvanceRevision(TKey key)
    {
        // With no active operation there is no captured revision to invalidate.
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var entry)) entry.Revision++;
        }
    }

    private void Release(TKey key, Entry entry, bool acquired)
    {
        lock (_gate)
        {
            if (acquired) entry.Semaphore.Release();
            if (--entry.References != 0) return;
            _entries.Remove(key);
            entry.Semaphore.Dispose();
        }
    }

    /// <summary>Keeps one semaphore and its revision alive across both the owner and every queued waiter.</summary>
    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int References;
        public long Revision;
    }

    /// <summary>Releases an acquired keyed operation exactly once.</summary>
    private sealed class Lease(KeyedOperationGate<TKey> owner, TKey key, Entry entry) : IDisposable
    {
        private KeyedOperationGate<TKey>? _owner = owner;

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.Release(key, entry, true);
        }
    }
}
