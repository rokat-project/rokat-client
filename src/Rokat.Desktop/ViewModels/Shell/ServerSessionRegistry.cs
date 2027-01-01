using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Serilog;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Serializes recovery and heartbeat ownership per saved server on the desktop dispatcher.</summary>
internal sealed class ServerSessionRegistry(ServerContextManager manager, ILogger logger, CancellationToken lifetime,
    Func<ServerContext, CancellationToken, Task> startChat,
    Func<ServerContext, CancellationToken, Task> runConnected)
{
    private readonly Dictionary<ServerContextKey, Session> _sessions = [];

    public event Action<ServerContextKey>? Retiring;
    public event Action<ServerContextEntry>? ActiveEntryRecovered;

    public async Task StartAsync(ServerContext context)
    {
        if (context is { SetupRequired: true, SessionToken: not null }) return;
        var key = new ServerContextKey(context.InstanceId, context.ServerAddress);
        if (!manager.Contexts.Any(item => item.Key == key && ReferenceEquals(item.Context, context))) return;
        if (_sessions.TryGetValue(key, out var previous) && ReferenceEquals(previous.Context, context) &&
            !previous.Cancellation.IsCancellationRequested) return;

        await StopAsync(key);
        lifetime.ThrowIfCancellationRequested();
        // Another start may already have resumed while the previous heartbeat was shutting down.
        var entry = manager.Contexts.FirstOrDefault(item => item.Key == key);
        if (entry is null || !ReferenceEquals(entry.Context, context) || _sessions.ContainsKey(key)) return;
        var session = new Session(context, lifetime);
        _sessions.Add(key, session);
        session.Completion = RunAsync(key, entry, session);
    }

    public async Task StopAsync(ServerContextKey key)
    {
        Retiring?.Invoke(key);
        if (!_sessions.TryGetValue(key, out var session)) return;
        await session.Cancellation.CancelAsync();
        await session.Completion;
    }

    public Task JoinAsync() => Task.WhenAll(_sessions.Values.Select(session => session.Completion).ToArray());

    private async Task RunAsync(ServerContextKey key, ServerContextEntry entry, Session session)
    {
        var token = session.Cancellation.Token;
        try
        {
            var delay = TimeSpan.FromSeconds(1);
            while (session.Context.SessionToken is null && entry.IsEnabled)
            {
                await Task.Delay(ApiRetryDelay.WithJitter(delay), token);
                if (!ReferenceEquals(entry.Context, session.Context) || !manager.Contexts.Contains(entry)) return;
                var recovered = await manager.RecoverAsync(entry, token);
                token.ThrowIfCancellationRequested();
                session.Context = recovered.Context;
                if (recovered.IsConnected)
                {
                    await startChat(session.Context, token);
                    token.ThrowIfCancellationRequested();
                    if (ReferenceEquals(entry, manager.ActiveContext)) ActiveEntryRecovered?.Invoke(entry);
                }
                else if (recovered.ErrorCode is not (nameof(AppApiError.Unreachable) or nameof(AppApiError.Timeout)
                         or nameof(AppApiError.RequestFailed) or ApiErrorCodes.RateLimited))
                {
                    if (ReferenceEquals(entry, manager.ActiveContext)) ActiveEntryRecovered?.Invoke(entry);
                    return;
                }

                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 10));
            }

            if (session.Context.SessionToken is not null && !session.Context.SetupRequired)
                await runConnected(session.Context, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.WriteSafeFailure(exception, "SavedServerSessionRetry");
        }
        finally
        {
            await session.Cancellation.CancelAsync();
            if (_sessions.Remove(key)) Retiring?.Invoke(key);
            session.Cancellation.Dispose();
        }
    }

    /// <summary>Keeps the cancellation source alive until recovery or the heartbeat has exited.</summary>
    private sealed class Session(ServerContext context, CancellationToken lifetime)
    {
        public ServerContext Context { get; set; } = context;
        public CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        public Task Completion { get; set; } = Task.CompletedTask;
    }
}
