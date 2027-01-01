using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Presents the two pending states of a server before its setup wizard is complete.</summary>
public sealed partial class MainWindowViewModel
{
    private const string ServerSetupRequiredCode = "ServerSetupRequired";

    private enum SetupConnectionStage
    {
        None,
        PasswordRequired,
        WaitingForCreator
    }

    private SetupConnectionStage _setupConnectionStage;

    public bool ShowSetupConnection =>
        IsServerConnectionPanelVisible && _setupConnectionStage != SetupConnectionStage.None;

    public bool ShowSetupPassword => _setupConnectionStage == SetupConnectionStage.PasswordRequired;

    public bool SetupConnectionErrorVisible =>
        ShowSetupConnection && ShowSetupPassword && _visibleConnectionErrorKey is not null;

    public string SetupConnectionAddress => _pendingLink?.ServerAddress.Authority ?? string.Empty;

    public TextValue SetupConnectionTitle => TextValue.Resource(ShowSetupPassword
        ? "SetupConnectionTitle"
        : "SetupConnectionWaitingTitle");

    private void SetSetupConnectionStage(SetupConnectionStage stage)
    {
        if (_setupConnectionStage == stage) return;
        _setupConnectionStage = stage;
        OnPropertyChanged(nameof(ShowSetupConnection));
        OnPropertyChanged(nameof(ShowServerPanelDetails));
        OnPropertyChanged(nameof(ServerPanelHasActions));
        OnPropertyChanged(nameof(ShowSetupPassword));
        OnPropertyChanged(nameof(SetupConnectionErrorVisible));
        OnPropertyChanged(nameof(SetupConnectionAddress));
        OnPropertyChanged(nameof(SetupConnectionTitle));
        OnPropertyChanged(nameof(ServerPanelIdentity));
        OnPropertyChanged(nameof(ServerPanelFeedback));
    }

    private void SetWaitingForServerSetup()
    {
        _activeState = null;
        _visibleConnectionErrorKey = null;
        ShowPasswordPrompt = false;
        SetSetupConnectionStage(SetupConnectionStage.WaitingForCreator);
        SetConnectionStatus("ConnectionError_ServerSetupRequired");
        RefreshConnectionErrorAvailability();
    }
}
