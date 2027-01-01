namespace Rokat.Desktop.Services.Cache;

/// <summary>Applies the reduced memory budget live and evicts idle records without interrupting active image leases.</summary>
public sealed partial class ClientCache
{
    public Task SetPerformanceModeAsync(bool enabled)
    {
        lock (_gate)
        {
            _memoryLimitBytes = enabled ? PerformanceMemoryBytes : MaximumMemoryBytes;
        }

        return RequestMemoryTrim();
    }

    private void OnImageIdle()
    {
        _ = RequestMemoryTrim();
    }

    private Task RequestMemoryTrim()
    {
        lock (_gate)
        {
            if (_clearing || _memoryBytes <= _memoryLimitBytes) return Task.CompletedTask;
            if (_memoryTrim is { IsCompleted: false }) return _memoryTrim;
            var token = _lifetime.Token;
            _memoryTrim = Task.Run(() => TrimMemoryAsync(token), token);
            // Lease releases have no awaiting UI command; observe failures while later admissions remain retryable.
            _ = _memoryTrim.ContinueWith(task => { _ = task.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return _memoryTrim;
        }
    }

    private async Task TrimMemoryAsync(CancellationToken token)
    {
        var entered = false;
        try
        {
            await _admissionGate.WaitAsync(token).ConfigureAwait(false);
            entered = true;
            while (true)
            {
                MemoryEntry candidate;
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (_clearing || _memoryBytes <= _memoryLimitBytes) return;
                    var oldest = _memory.Where(pair => pair.Value.CanEvict()).MinBy(pair => pair.Value.Touch);
                    if (oldest.Value is null) return;
                    candidate = oldest.Value;
                    _memory.Remove(oldest.Key);
                }

                await Retire(candidate).WaitAsync(token).ConfigureAwait(false);
            }
        }
        finally
        {
            if (entered) _admissionGate.Release();
            bool retry;
            lock (_gate)
            {
                _memoryTrim = null;
                retry = !token.IsCancellationRequested && !_clearing && _memoryBytes > _memoryLimitBytes &&
                        _memory.Values.Any(entry => entry.CanEvict());
            }

            // A lease can become idle as the previous pass is finishing; do not lose that notification.
            if (retry) _ = RequestMemoryTrim();
        }
    }
}
