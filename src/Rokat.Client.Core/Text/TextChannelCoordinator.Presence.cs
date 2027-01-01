using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Text;

/// <summary>Repairs expired channel subscriptions without replaying on a throttled heartbeat.</summary>
public sealed partial class TextChannelCoordinator
{
    // The presence loop owns one tick at a time. Cancel admission to the old hub before
    // credential rotation and join any asynchronous callbacks before disposing its token.
    private CancellationTokenSource? _pendingPresence;
    private Task? _retiringPresence;

    private void RetirePendingPresence() => _retiringPresence ??= _pendingPresence?.CancelAsync();

    private async Task KeepPresenceAsync()
    {
        try
        {
            // One clock, independent consumers. A slow replay must not let an active game expire.
            var heartbeats = System.Threading.Channels.Channel.CreateBounded<bool>(1);
            var interval = TimeSpan.FromSeconds(15);
            await using var timer = _timeProvider.CreateTimer(_ =>
            {
                if (State != TextConnectionState.Connected) return;
                RequestGameActivityPublish();
                heartbeats.Writer.TryWrite(true);
            }, null, interval, interval);
            while (await heartbeats.Reader.ReadAsync(_lifetime.Token).ConfigureAwait(false))
            {
                using var tick = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                Guid[] channelIds;
                long generation;
                long revision;
                lock (_scopeGate)
                {
                    if (State != TextConnectionState.Connected) continue;
                    // A topic being prepared for navigation does not own a renewable lease yet.
                    channelIds = [.. _channels.Values.Where(x => HasChat(x) && IsReadableChannel(x.Id) &&
                        (x.Type != ChannelType.ForumPost || x.Id == _openedForumPost)).Select(x => x.Id)];
                    if (channelIds.Length == 0) continue;
                    generation = _connectionGeneration;
                    revision = _bootstrapRevision;
                    _pendingPresence = tick;
                }

                try
                {
                    await MaintainPresenceAsync(channelIds, generation, revision, tick.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (tick.IsCancellationRequested)
                {
                    // A replacement connection owns the next tick.
                }
                finally
                {
                    Task? retiring;
                    lock (_scopeGate)
                    {
                        retiring = _retiringPresence;
                        _retiringPresence = null;
                        _pendingPresence = null;
                    }

                    if (retiring is not null) await retiring.ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            OperationFailed?.Invoke(this, exception);
        }
    }

    private async Task MaintainPresenceAsync(Guid[] channelIds, long generation, long revision, CancellationToken token)
    {
        IReadOnlyList<ChannelHeartbeatStatus>? statuses = null;
        Exception? batchFailure = null;
        try
        {
            statuses = await _presence.HeartbeatAsync(channelIds, token).ConfigureAwait(false);
            if (statuses is null) return;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (ChannelPresenceSession.PresenceBatchException<ChannelHeartbeatStatus> exception)
        {
            statuses = exception.Completed;
            batchFailure = exception.InnerException;
        }
        catch (Exception exception)
        {
            batchFailure = exception;
        }

        token.ThrowIfCancellationRequested();
        // Missing replies from a throttled batch need no replay. Earlier replies still apply.
        var throttled = batchFailure is AppApiException { IsRateLimited: true };
        if (statuses is null && throttled) return;

        var replies = new Dictionary<Guid, ChannelHeartbeatStatus?>(channelIds.Length);
        foreach (var id in channelIds) replies.Add(id, null);
        var invalid = false;
        var repairs = 0;
        foreach (var status in statuses ?? [])
        {
            if (status is null || !replies.TryGetValue(status.ChannelId, out var existing) || existing is not null)
            {
                invalid = true;
                continue;
            }

            replies[status.ChannelId] = status;
            if (status.ErrorCode is not (null or ApiErrorCodes.TypingRateLimited)) repairs++;
        }

        // After sleep or a lost response, serial repair can take longer than the leases.
        if (!throttled) repairs += channelIds.Length - (statuses?.Count ?? 0);
        if (invalid || repairs > 1)
        {
            await RestorePresenceBatchAsync(generation, revision, replies, token).ConfigureAwait(false);
            return;
        }

        foreach (var id in channelIds)
        {
            var status = replies[id];
            if (status is null && throttled || status?.ErrorCode == ApiErrorCodes.TypingRateLimited) continue;
            bool topic;
            lock (_scopeGate)
            {
                if (!IsCurrentPresenceOperation(id, generation)) continue;
                topic = _channels[id].Type == ChannelType.ForumPost;
            }

            try
            {
                if (status?.ErrorCode == ApiErrorCodes.Forbidden)
                    throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.Forbidden);
                if (status is null && batchFailure is OperationCanceledException or
                    AppApiException { ServerCode: ApiErrorCodes.Forbidden })
                    throw batchFailure;
                if (status is null || status.ErrorCode is not null)
                {
                    if (topic) await _topicLeaseGate.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        lock (_scopeGate)
                        {
                            if (!IsCurrentPresenceOperation(id, generation) || topic && _openedForumPost != id) continue;
                        }

                        await SubscribeAndReplayChannelAsync(id, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (topic) _topicLeaseGate.Release();
                    }

                    await DrainLiveBufferAsync(token).ConfigureAwait(false);
                }

                lock (_scopeGate)
                {
                    if (IsCurrentPresenceOperation(id, generation) && _presence.Recover(id))
                        PresenceRecovered?.Invoke(this, id);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (AppApiException exception) when (exception.ServerCode == ApiErrorCodes.Forbidden)
            {
                replies[id] = new ChannelHeartbeatStatus(id, ApiErrorCodes.Forbidden);
                await RestorePresenceBatchAsync(generation, revision, replies, token).ConfigureAwait(false);
                return;
            }
            catch (Exception exception)
            {
                lock (_scopeGate)
                {
                    if (!IsCurrentPresenceOperation(id, generation)) continue;
                    _presence.Fail(id);
                    PresenceFailed?.Invoke(this, id, exception);
                }

                // An open socket can no longer deliver the events that this channel needs.
                StartRecovery(generation);
                return;
            }
        }
    }

    private async Task SubscribeAndReplayChannelAsync(Guid id, CancellationToken token)
    {
        var boundaries = await _presence.SubscribeAsync(
                [new SubscribeChannelRequest(Guid.NewGuid(), id, _events.GetAppliedSequence(id))], token)
            .ConfigureAwait(false);
        await ReplayChannelAsync(id, token, boundaries[id]).ConfigureAwait(false);
    }

    private async Task RestorePresenceBatchAsync(long generation, long revision,
        Dictionary<Guid, ChannelHeartbeatStatus?> statuses, CancellationToken token)
    {
        lock (_scopeGate)
        {
            if (generation != _connectionGeneration || State != TextConnectionState.Connected) return;
            // A newer bootstrap may already have restored access. Revoking the scope also
            // discards local drafts, so recheck permissions before acting on an older denial.
            if (revision == _bootstrapRevision)
                foreach (var (id, status) in statuses)
                    if (status?.ErrorCode == ApiErrorCodes.Forbidden && IsReadableChannel(id))
                        InvalidateScope(id);
        }

        try
        {
            await BootstrapAndReplayAsync(token, expectedGeneration: generation).ConfigureAwait(false);
            lock (_scopeGate)
            {
                foreach (var id in statuses.Keys)
                    if (IsCurrentPresenceOperation(id, generation) && _presence.Recover(id))
                        PresenceRecovered?.Invoke(this, id);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (token.IsCancellationRequested) return;
            OperationFailed?.Invoke(this, exception);
            StartRecovery(generation);
        }
    }

    private bool IsCurrentPresenceOperation(Guid channelId, long generation)
    {
        return !_lifetime.IsCancellationRequested && generation == _connectionGeneration &&
               State == TextConnectionState.Connected && IsReadableChannel(channelId);
    }
}
