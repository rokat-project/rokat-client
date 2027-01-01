using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Text;

/// <summary>Serializes current game presence with heartbeat refresh and preserves privacy across reconnects.</summary>
public sealed partial class TextChannelCoordinator
{
    private readonly SemaphoreSlim _gamePublishGate = new(1, 1);
    private GameActivityDto? _desiredGameActivity;
    private readonly Dictionary<Guid, long> _gameVersions = [];
    private readonly SemaphoreSlim _gamePublishSignal = new(0, 1);
    private readonly Lock _gameLoopGate = new();
    private Task? _gamePresenceLoop;
    private long _gameClearedGeneration = -1;
    public event Action<TextChannelCoordinator, GameActivityChanged>? GameActivityChanged;
    public event Action<TextChannelCoordinator, Exception>? GameActivityPublishFailed;

    public async Task SetGameActivityAsync(GameActivityDto? activity, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        Volatile.Write(ref _desiredGameActivity, activity);
        if (State == TextConnectionState.Connected &&
            !await PublishGameActivityAsync(linked.Token).ConfigureAwait(false))
            RequestGameActivityPublish();
    }

    private void RequestGameActivityPublish()
    {
        lock (_gameLoopGate)
        {
            if (_disposed) return;
            _gamePresenceLoop ??= KeepGamePresenceAsync();
            if (_gamePublishSignal.CurrentCount == 0) _gamePublishSignal.Release();
        }
    }

    private async Task<bool> PublishGameActivityAsync(CancellationToken cancellationToken)
    {
        await _gamePublishGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var generation = Volatile.Read(ref _connectionGeneration);
        try
        {
            if (_disposed || State != TextConnectionState.Connected) return true;

            var activity = Volatile.Read(ref _desiredGameActivity);
            if (activity is null && _gameClearedGeneration == generation) return true;
            _gameClearedGeneration = -1;
            await _realtime
                .SetGameActivityAsync(
                    new UpdateGameActivityRequest(Guid.NewGuid(), activity),
                    cancellationToken).ConfigureAwait(false);
            _gameClearedGeneration = activity is null && generation == Volatile.Read(ref _connectionGeneration)
                ? generation : -1;
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception) when (_disposed || generation != Volatile.Read(ref _connectionGeneration))
        {
            return true;
        }
        catch (AppApiException exception) when (exception.StatusCode is 401 or 403 ||
                                                exception.ServerCode is ApiErrorCodes.Forbidden
                                                    or ApiErrorCodes.SessionExpired or ApiErrorCodes.SessionRevoked
                                                    or ApiErrorCodes.Banned)
        {
            lock (_scopeGate)
            {
                if (!_disposed)
                    State = TextConnectionState.Failed;
            }

            StateChanged?.Invoke(this);
            OperationFailed?.Invoke(this, exception);
            throw;
        }
        catch (Exception exception)
        {
            GameActivityPublishFailed?.Invoke(this, exception);
            return exception is not (TimeoutException or HttpRequestException or IOException
                       or OperationCanceledException) &&
                   exception is not AppApiException { Code: AppApiError.Unreachable or AppApiError.Timeout } &&
                   exception is not AppApiException
                   {
                       Code: AppApiError.RequestFailed, ServerCode: null or ApiErrorCodes.InternalError
                   } &&
                   exception is not AppApiException { ServerCode: ApiErrorCodes.GameActivityRateLimited } &&
                   exception is not AppApiException { StatusCode: >= 500 or 408 or 429 };
        }
        finally
        {
            _gamePublishGate.Release();
        }
    }

    private async Task KeepGamePresenceAsync()
    {
        await Task.Yield();
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                await _gamePublishSignal.WaitAsync(_lifetime.Token).ConfigureAwait(false);
                for (var attempt = 0; attempt < 4 && State == TextConnectionState.Connected; attempt++)
                {
                    if (attempt > 0)
                        await Task.Delay(TimeSpan.FromSeconds(attempt), _timeProvider, _lifetime.Token)
                            .ConfigureAwait(false);
                    try
                    {
                        if (await PublishGameActivityAsync(_lifetime.Token).ConfigureAwait(false)) break;
                    }
                    catch (AppApiException) when (State == TextConnectionState.Failed)
                    {
                        break;
                    }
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

    private Task OnGameActivityChangedAsync(GameActivityChanged notice)
    {
        if (_disposed || State != TextConnectionState.Connected || notice.UserId == Guid.Empty)
            return Task.CompletedTask;
        lock (_gameVersions)
        {
            if (_gameVersions.TryGetValue(notice.UserId, out var previous) && notice.Version <= previous)
                return Task.CompletedTask;
            _gameVersions[notice.UserId] = notice.Version;
        }

        GameActivityChanged?.Invoke(this, notice);
        return Task.CompletedTask;
    }
}
