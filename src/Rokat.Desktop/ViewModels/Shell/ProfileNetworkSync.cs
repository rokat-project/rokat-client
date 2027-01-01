using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Application.Network;
using Serilog;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Coalesces edits and serializes automatic sync with explicit Network commands.</summary>
internal sealed class ProfileNetworkSync(NetworkSyncService service, NetworkSessionDirectory directory,
    Func<bool> restoringContexts, ILogger logger, CancellationToken lifetime)
{
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly SemaphoreSlim _operation = new(1, 1);
    private CancellationTokenSource? _automatic;
    private Task? _loop;
    private bool _readProblem;

    public NetworkSyncService Service => service;
    public NetworkSessionDirectory Directory => directory;
    public event Action<NetworkAction?>? StatusChanged;
    public event Action? ReadFailed;

    public void Start() => _loop ??= RunAsync(lifetime);

    public void QueueChange()
    {
        if (lifetime.IsCancellationRequested || _signal.CurrentCount > 0) return;
        _signal.Release();
    }

    private async Task RunAsync(CancellationToken token)
    {
        var initialized = false;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (!initialized)
                {
                    await Task.Run(() => service.InitializeAsync(token), token);
                    initialized = true;
                    StatusChanged?.Invoke(null);
                }
                else
                {
                    await _signal.WaitAsync(TimeSpan.FromSeconds(30), token);
                }
                await Task.Delay(TimeSpan.FromMilliseconds(750), token);
                await _signal.WaitAsync(0, CancellationToken.None);
                if (restoringContexts())
                {
                    QueueChange();
                    continue;
                }

                await _operation.WaitAsync(token);
                try
                {
                    using var run = CancellationTokenSource.CreateLinkedTokenSource(token);
                    _automatic = run;
                    var sessions = await directory.ReadAsync(refresh: false, run.Token);
                    if (sessions.Length == 0 && service.Status.Copies.Count == 0 && !service.HasPendingReplacements) continue;
                    await Task.Run(() => service.SynchronizeAsync(sessions, run.Token), run.Token);
                    StatusChanged?.Invoke(null);
                    _readProblem = false;
                }
                finally
                {
                    _automatic = null;
                    _operation.Release();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                logger.WriteSafeFailure(error, "NetworkSync");
                if (!_readProblem) ReadFailed?.Invoke();
                _readProblem = true;
                if (!initialized)
                {
                    try { await _signal.WaitAsync(TimeSpan.FromMinutes(1), token); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                }
            }
        }
    }

    public async Task ExecuteAsync(NetworkAction action, Guid? id, string? code)
    {
        if (action is NetworkAction.DisableSync or NetworkAction.DisableRecommendations)
            _automatic?.Cancel();
        var token = lifetime;
        await _operation.WaitAsync(token);
        try
        {
            var sessions = await directory.ReadAsync(action == NetworkAction.Retry, token);
            await Task.Run(() => service.ExecuteAsync(action, sessions, id, code, token), token);
            StatusChanged?.Invoke(action);
        }
        finally { _operation.Release(); }
    }

    public async Task StopAsync()
    {
        if (_loop is not null) await _loop;
        await service.DisposeAsync();
    }
}
