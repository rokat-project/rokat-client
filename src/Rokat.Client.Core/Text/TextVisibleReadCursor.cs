namespace Rokat.Client.Core.Text;

/// <summary>Coalesces actually visible progress and serializes local read updates independently of rendering.</summary>
public sealed class TextVisibleReadCursor(
    Func<Guid, long, CancellationToken, Task> markRead,
    Func<Guid, long> getConfirmedSequence,
    Func<Guid, bool> canRead,
    Action<Exception>? onFailure = null) : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _scope;
    private Guid? _channel;
    private long _desired;
    private long _generation;
    private bool _draining;
    private bool _disposed;
    private Task _worker = Task.CompletedTask;

    public void SetVisibleChannel(Guid? channel)
    {
        lock (_gate)
        {
            if (_disposed || _channel == channel) return;
            _channel = channel;
            ResetProgress();
        }
    }

    /// <summary>Забывает видимые сообщения из прежней истории, сохраняя выбранный канал.</summary>
    public void ResetHistory(Guid channel)
    {
        lock (_gate)
        {
            if (!_disposed && _channel == channel) ResetProgress();
        }
    }

    private void ResetProgress()
    {
        _scope?.Cancel();
        _scope?.Dispose();
        _scope = _channel.HasValue ? CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token) : null;
        _desired = 0;
        _generation++;
    }

    public void Invalidate(Guid channel)
    {
        lock (_gate)
        {
            if (_channel == channel)
                SetVisibleChannel(null);
        }
    }

    public void ReportVisibleSequence(long sequence)
    {
        lock (_gate)
        {
            if (_disposed || _channel is null || sequence <= 0) return;
            _desired = Math.Max(_desired, sequence);
            // Layout notifications often repeat an already recorded viewport.
            if (_draining || getConfirmedSequence(_channel.Value) >= _desired) return;
            _draining = true;
            _worker = Task.Run(DrainAsync);
        }
    }

    private async Task DrainAsync()
    {
        var failures = 0;
        long previousGeneration = -1;
        while (true)
        {
            Guid channel;
            long sequence, generation;
            CancellationToken token;
            lock (_gate)
            {
                if (_disposed || _channel is null || _desired == 0)
                {
                    _draining = false;
                    return;
                }

                channel = _channel.Value;
                sequence = _desired;
                generation = _generation;
                token = _scope!.Token;
            }

            if (generation != previousGeneration)
            {
                failures = 0;
                previousGeneration = generation;
            }

            if (!canRead(channel))
            {
                lock (_gate)
                {
                    if (_generation == generation)
                        SetVisibleChannel(null);
                }

                continue;
            }

            if (getConfirmedSequence(channel) >= sequence)
                lock (_gate)
                {
                    if (_generation != generation || _desired > sequence) continue;
                    _draining = false;
                    return;
                }

            try
            {
                token.ThrowIfCancellationRequested();
                await markRead(channel, sequence, token).ConfigureAwait(false);
                if (getConfirmedSequence(channel) >= sequence)
                {
                    failures = 0;
                    continue;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                continue;
            }
            catch (Exception exception)
            {
                onFailure?.Invoke(exception);
            }

            // Failed local updates leave desired progress intact. Scope
            // cancellation interrupts the wait; another channel gets its own fresh delay.
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1 << Math.Min(failures++, 3)), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task worker;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _channel = null;
            _desired = 0;
            _lifetime.Cancel();
            _scope?.Cancel();
            worker = _worker;
        }

        await worker.ConfigureAwait(false);
        _scope?.Dispose();
        _lifetime.Dispose();
    }
}
