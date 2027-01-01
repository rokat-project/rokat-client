using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Owns the password entry and submit command for a pending server connection.</summary>
public sealed partial class ConnectionFormViewModel(string password, Func<string, bool> canConnect,
    Func<string, Task> connect, bool isSetupPassword = false) : ObservableObject, IDisposable
{
    private bool _disposed;

    public bool IsSetupPassword { get; } = isSetupPassword;

    public TextValue PasswordLabel =>
        TextValue.Resource(IsSetupPassword ? "SetupConnectionPassword" : "UiServerPassword");

    public TextValue ConnectLabel => TextValue.Resource(IsSetupPassword ? "SetupConnectionContinue" : "Connect");

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    public partial string Password { get; set; } = password;

    public void RefreshAvailability()
    {
        ConnectCommand.NotifyCanExecuteChanged();
    }

    private bool CanConnect()
    {
        return !_disposed && canConnect(Password);
    }

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private Task ConnectAsync()
    {
        return CanConnect() ? connect(Password) : Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Password = string.Empty;
    }
}
