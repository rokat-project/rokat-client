using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Connections;

/// <summary>Maintains one server session's activity independently of chat startup and directory reads.</summary>
public sealed class ServerPresenceCoordinator(IAppApi api, TimeProvider? timeProvider = null)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> _signals = new();

    /// <summary>Changes visibility only for an explicitly selected, connected server profile.</summary>
    public async Task<PresenceHeartbeatResponse> SetPresenceAsync(ServerContext context, PresenceStatus status,
        CancellationToken token)
    {
        if (api is not IPresenceApi presence || context.State != ServerContextState.Connected ||
            context.SessionToken is not { } session) throw new InvalidOperationException("No connected profile.");
        var response = await presence.SetPresenceAsync(context.ServerAddress, session,
            new UpdatePresenceRequest(Guid.NewGuid(), status), token).ConfigureAwait(false);
        return context.SessionToken != session
            ? throw new OperationCanceledException("The selected session changed.")
            : response;
    }

    public void SignalChange()
    {
        foreach (var signal in _signals.Values)
            try
            {
                if (signal.CurrentCount == 0) signal.Release();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SemaphoreFullException)
            {
                /* Another concurrent change already queued this heartbeat. */
            }
    }

    public async Task RunAsync(Func<ServerContext?> currentContext, CancellationToken cancellationToken,
        Action<Exception>? onFailure = null, Func<ServerContext, bool>? isActive = null,
        Action<ServerContext, PresenceHeartbeatResponse, long>? onPresence = null,
        Func<long>? selectionRevision = null)
    {
        ArgumentNullException.ThrowIfNull(currentContext);
        var id = Guid.NewGuid();
        using var signal = new SemaphoreSlim(0, 1);
        _signals[id] = signal;
        var retryNotBefore = 0L;
        try
        {
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                var retryDelay = retryNotBefore - Environment.TickCount64;
                if (retryDelay > 0)
                    await Task.Delay(TimeSpan.FromMilliseconds(retryDelay), timeProvider ?? TimeProvider.System,
                        cancellationToken).ConfigureAwait(false);
                var context = currentContext();
                if (context?.State != ServerContextState.Connected || context.SessionToken is not { } token)
                    continue;

                try
                {
                    var revision = selectionRevision?.Invoke() ?? 0;
                    var response = await api.SendPresenceHeartbeatAsync(context.ServerAddress, token,
                        new PresenceHeartbeatRequest(Guid.NewGuid(), isActive?.Invoke(context) ?? true),
                        cancellationToken).ConfigureAwait(false);
                    if (ReferenceEquals(currentContext(), context) && context.SessionToken == token)
                        onPresence?.Invoke(context, response, revision);
                    retryNotBefore = 0;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (AppApiException exception) when (exception.IsRateLimited)
                {
                    var delay = ApiRetryDelay.WithJitter(TimeSpan.FromSeconds(1), exception.RetryAfter);
                    retryNotBefore = Environment.TickCount64 + (long)Math.Ceiling(delay.TotalMilliseconds);
                }
                catch (Exception exception)
                {
                    onFailure?.Invoke(exception);
                }
            } while (await WaitForChangeAsync(signal, cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            _signals.TryRemove(id, out _);
        }
    }

    private async Task<bool> WaitForChangeAsync(SemaphoreSlim signal, CancellationToken cancellationToken)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var changed = signal.WaitAsync(wait.Token);
        var elapsed = Task.Delay(ApiRetryDelay.WithJitter(PresenceConstants.HeartbeatInterval),
            timeProvider ?? TimeProvider.System, wait.Token);
        var completed = await Task.WhenAny(changed, elapsed).ConfigureAwait(false);
        await completed.ConfigureAwait(false);
        await wait.CancelAsync().ConfigureAwait(false);
        return true;
    }
}
