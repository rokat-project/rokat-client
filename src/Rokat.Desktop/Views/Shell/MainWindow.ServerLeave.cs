using Rokat.Client.Core.Connections;
using Rokat.Desktop.ViewModels.Shell;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Owns the server departure dialog for the current shell and closes it when its view model detaches.</summary>
public sealed partial class MainWindow
{
    private Servers.ServerLeaveWindow? _serverLeaveWindow;

    private async Task<bool> ConfirmServerLeaveAsync(ServerContextEntry entry, ServerLeaveAction action,
        CancellationToken token)
    {
        if (!IsVisible || _serverLeaveWindow is not null) return false;
        var dialog = new Servers.ServerLeaveWindow(entry.ServerName, entry.ServerAddress.AbsoluteUri, action);
        _serverLeaveWindow = dialog;
        try
        {
            return await dialog.ShowConfirmationAsync(this, token);
        }
        finally
        {
            if (ReferenceEquals(_serverLeaveWindow, dialog)) _serverLeaveWindow = null;
        }
    }

    private void CloseServerLeaveConfirmation()
    {
        if (_serverLeaveWindow is { IsVisible: true } dialog) dialog.Close(false);
    }
}
