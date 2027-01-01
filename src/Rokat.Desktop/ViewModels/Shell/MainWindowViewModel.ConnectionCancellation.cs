using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Owns cancellation of the current connection attempt and retires any session it already published.</summary>
public sealed partial class MainWindowViewModel
{
    private CancellationTokenSource? _connectionAttemptCancellation;

    private bool CanCancelServerConnection()
    {
        return IsServerConnecting &&
               _connectionAttemptCancellation is { IsCancellationRequested: false };
    }

    [RelayCommand(CanExecute = nameof(CanCancelServerConnection))]
    private void CancelServerConnection()
    {
        _connectionAttemptCancellation?.Cancel();
        CancelServerConnectionCommand.NotifyCanExecuteChanged();
    }

    private void BeginServerConnection(CancellationTokenSource cancellation)
    {
        if (!_restoringSavedContexts) CurrentPage = WorkspacePage.Main;
        _connectionAttemptCancellation = cancellation;
        IsServerConnecting = true;
        CancelServerConnectionCommand.NotifyCanExecuteChanged();
    }

    private void EndServerConnection()
    {
        _connectionAttemptCancellation = null;
        IsServerConnecting = false;
        CancelServerConnectionCommand.NotifyCanExecuteChanged();
    }

    private async Task HandleConnectionCancellationAsync(ServerContextEntry? connected, ServerContextEntry? previous,
        bool updatedLiveConnection = false)
    {
        if (connected is not null && _contextManager is not null)
        {
            if (updatedLiveConnection)
            {
                // The refreshed session replaced the live entry in place; keep that server connected and
                // finish rebinding its chat after the cancelled attempt instead of disabling it.
                try
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await StartChatAsync(connected.Context, activate: false, cleanup.Token).ConfigureAwait(true);
                }
                catch (Exception exception)
                {
                    _logger.WriteSafeFailure(exception, "CancelledConnectionRebind");
                }
            }
            else
                try
                {
                    await StopContextSessionAsync(connected.Context).ConfigureAwait(true);
                    await StopChatAsync(connected.Context).ConfigureAwait(true);
                    if (Voice is not null) await Voice.DisconnectContextAsync(connected).ConfigureAwait(true);
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await _contextManager.DisableAsync(connected, cleanup.Token).ConfigureAwait(true);
                }
                catch (Exception exception)
                {
                    _logger.WriteSafeFailure(exception, "CancelledConnectionCleanup");
                }
        }

        if (previous is not null && Contexts.Contains(previous)) SelectContext(previous, explicitSelection: false);
        else if (ActiveContext is { } active) SelectContext(active, explicitSelection: false);
        else _activeState = null;
        _visibleConnectionErrorKey = null;
        RefreshConnectionErrorAvailability();
        ShowPasswordPrompt = false;
        SetSetupConnectionStage(SetupConnectionStage.None);
        SetConnectionStatus("ConnectionCancelled");
        NotifyContextSelection();
    }
}
