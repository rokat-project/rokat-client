using Rokat.Client.Core.Connections;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Owns the server trust review dialog for the current shell.</summary>
public sealed partial class MainWindow
{
    private Servers.ServerTrustChangeWindow? _serverTrustChangeWindow;

    private async Task<bool> ConfirmServerTrustChangeAsync(ServerTrustChange change, CancellationToken token)
    {
        if (!IsVisible || _serverTrustChangeWindow is not null || _serverLeaveWindow is not null) return false;
        var dialog = new Servers.ServerTrustChangeWindow(change);
        _serverTrustChangeWindow = dialog;
        try
        {
            return await dialog.ShowConfirmationAsync(this, token);
        }
        finally
        {
            if (ReferenceEquals(_serverTrustChangeWindow, dialog)) _serverTrustChangeWindow = null;
        }
    }

    private void CloseServerTrustChangeConfirmation()
    {
        if (_serverTrustChangeWindow is { IsVisible: true } dialog) dialog.Close(false);
    }
}
