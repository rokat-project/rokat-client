using CommunityToolkit.Mvvm.Input;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Presents the connection action for a pending server when no password prompt is active.</summary>
public sealed partial class MainWindowViewModel
{
    public bool ShowPendingServerConnection => _pendingLink is { } link &&
                                               (ActiveContext is not { IsConnected: true } active ||
                                                active.ServerAddress != link.ServerAddress) &&
                                               !ShowPasswordPrompt;

    private bool CanContinueServerConnection()
    {
        return !IsBusy && _pendingLink is not null &&
               !ShowPasswordPrompt;
    }

    [RelayCommand(CanExecute = nameof(CanContinueServerConnection))]
    private Task ContinueServerConnectionAsync()
    {
        var reviewed = _pendingLink?.ServerAddress == ServerDetails.Address ? ServerDetails.VerifiedInfo : null;
        var navigation = _pendingNewsNavigation?.Source.ServerAddress == _pendingLink?.ServerAddress
            ? _pendingNewsNavigation : null;
        return ActivateCoreAsync(ConnectionLinkText, navigation, reviewed, _pendingSelectedServer);
    }
}
