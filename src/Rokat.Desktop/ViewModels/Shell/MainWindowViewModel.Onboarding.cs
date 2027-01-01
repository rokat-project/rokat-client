using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Starts desktop services for the session authenticated by the first-launch wizard.</summary>
public sealed partial class MainWindowViewModel
{
    public async Task AdoptOnboardingConnectionAsync(ServerContext context)
    {
        if (_contextManager is null) return;
        try
        {
            await _connectionOperationGate.WaitAsync(_lifetime.Token);
            try
            {
                var entry = _contextManager.AdoptConnectedContext(context);

                SelectContext(entry);
                _activeState = new DesktopConnectionState(DesktopConnectionStage.Connected, Context: context);
                await StartContextSessionAsync(context);
                await StartChatAsync(context);
                NotifyContextSelection();
            }
            finally
            {
                _connectionOperationGate.Release();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            _logger.WriteSafeFailure(error, "OnboardingConnectionHandoff");
            SetConnectionError("RequestFailed", mutateState: false);
        }
    }
}
