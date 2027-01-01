using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Text;

/// <summary>Shares the bounded retry policy for heartbeats and subscriptions on a single text connection.</summary>
internal sealed class ChannelPresenceSession(ITextRealtimeClient realtime, TimeProvider clock, Action checkSession) : IDisposable
{
    // A maximum-length JSON subscription is about 141 bytes. Leave room for the SignalR envelope
    // below the server's 256 KiB receive limit and stay within its 4096-channel work burst.
    private const int MaximumBatchSize = 1536;

    // The short retry window (250 + 500 ms) replenishes 384 channels at 512 per second.
    // A larger request needs the longer backoff even when it fits in one SignalR message.
    private const int MaximumShortRetryChannels = 384;
    private static readonly TimeSpan BatchInterval = TimeSpan.FromMilliseconds(110);

    // Failure transitions are consumed by the coordinator under its channel scope lock.
    private readonly HashSet<Guid> _failed = [];
    private readonly SemaphoreSlim _batchGate = new(1, 1);

    public void Dispose() => _batchGate.Dispose();

    public void Fail(Guid channelId) => _failed.Add(channelId);
    public bool Recover(Guid channelId) => _failed.Remove(channelId);

    /// <summary>Returns null when the current full subscription pass is already renewing the leases.</summary>
    public Task<IReadOnlyList<ChannelHeartbeatStatus>?> HeartbeatAsync(Guid[] channels, CancellationToken token) =>
        ExecuteBatchesAsync(channels, async (batch, cancellation) =>
        {
            var result = await realtime.HeartbeatChannelsAsync(batch, cancellation).ConfigureAwait(false)
                         ?? throw new AppApiException(AppApiError.InvalidResponse);
            return result.Count > 0 && result.All(status => status?.ErrorCode == ApiErrorCodes.TypingRateLimited)
                ? throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.TypingRateLimited)
                : result;
        }, token, heartbeat: true);

    public async Task<Dictionary<Guid, long>> SubscribeAsync(
        IReadOnlyList<SubscribeChannelRequest> requests, CancellationToken token)
    {
        var acknowledged = await ExecuteBatchesAsync(requests,
            (batch, cancellation) => realtime.SubscribeChannelsAsync(batch, cancellation), token).ConfigureAwait(false);
        if (acknowledged is null || acknowledged.Count != requests.Count)
            throw new AppApiException(AppApiError.InvalidResponse);

        // Opening a topic and repairing a single lease require the same confirmation as bootstrap.
        var boundaries = new Dictionary<Guid, long>(requests.Count);
        foreach (var item in acknowledged)
            if (item is not { Subscription: { IsSubscribed: true, CurrentSequence: >= 0 } subscription } ||
                !boundaries.TryAdd(subscription.ChannelId, subscription.CurrentSequence))
                throw new AppApiException(AppApiError.InvalidResponse);
        if (requests.Any(request => !boundaries.ContainsKey(request.ChannelId)))
            throw new AppApiException(AppApiError.InvalidResponse);
        return boundaries;
    }

    private async Task<IReadOnlyList<TResult>?> ExecuteBatchesAsync<TItem, TResult>(IReadOnlyList<TItem> items,
        Func<IReadOnlyList<TItem>, CancellationToken, Task<IReadOnlyList<TResult>>> command, CancellationToken token,
        bool heartbeat = false)
    {
        if (items.Count <= MaximumShortRetryChannels)
            return await RetryAsync(() => command(items, token), token, false).ConfigureAwait(false);

        // Heartbeats and subscriptions spend the same per-connection work budget.
        // Interleaving two long runs can exhaust every retry of one while the other progresses.
        if (heartbeat)
        {
            // A new subscription refresh also renews leases. Skip this tick instead of spending
            // another full window on the same channels immediately after the refresh.
            if (!await _batchGate.WaitAsync(0, token).ConfigureAwait(false)) return null;
        }
        else await _batchGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (items.Count <= MaximumBatchSize)
                return await RetryAsync(() => command(items, token), token, true).ConfigureAwait(false);

            var results = new List<TResult>(items.Count);
            for (var offset = 0; offset < items.Count; offset += MaximumBatchSize)
            {
                // The server also limits presence batches to one per 100 ms per connection.
                if (offset != 0)
                    await Task.Delay(BatchInterval, clock, token).ConfigureAwait(false);

                var size = Math.Min(MaximumBatchSize, items.Count - offset);
                var batch = new TItem[size];
                for (var index = 0; index < size; index++) batch[index] = items[offset + index];
                try
                {
                    var result = await RetryAsync(() => command(batch, token), token, true).ConfigureAwait(false);
                    results.AddRange(result ?? throw new AppApiException(AppApiError.InvalidResponse));
                }
                catch (Exception exception) when (heartbeat && results.Count > 0 &&
                                                   exception is not OperationCanceledException)
                {
                    throw new PresenceBatchException<TResult>(results, exception);
                }
            }

            return results;
        }
        finally
        {
            _batchGate.Release();
        }
    }

    /// <summary>Retains successful heartbeat replies if a later batch cannot be delivered.</summary>
    internal sealed class PresenceBatchException<T>(IReadOnlyList<T> completed, Exception cause)
        : Exception("A presence batch failed after earlier batches completed.", cause)
    {
        public IReadOnlyList<T> Completed { get; } = completed;
    }

    private async Task<T> RetryAsync<T>(Func<Task<T>> command, CancellationToken cancellationToken, bool largeRequest)
    {
        for (var retry = 0; ; retry++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            checkSession();
            try
            {
                return await command().ConfigureAwait(false);
            }
            catch (AppApiException exception) when
                (exception.IsRateLimited && retry < (largeRequest ? 5 : 2))
            {
                // Large batches can exhaust the server's work bucket. Allow time for it to refill,
                // while retrying only the rejected batch and respecting any server-provided delay.
                var backoff = largeRequest
                    ? TimeSpan.FromMilliseconds(250 * (1 << retry))
                    : TimeSpan.FromMilliseconds(250 * (retry + 1));
                await Task.Delay(ApiRetryDelay.WithJitter(backoff, exception.RetryAfter), clock, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }
}
