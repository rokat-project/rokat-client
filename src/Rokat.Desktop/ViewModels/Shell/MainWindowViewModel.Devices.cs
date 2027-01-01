using Rokat.Client.Transport.Http;

namespace Rokat.Desktop.ViewModels.Shell;

public sealed partial class MainWindowViewModel
{
    private HttpAppApi? _deviceApi;

    public DeviceSettingsViewModel? DeviceSettings { get; private set; }

    public void ConfigureDeviceSettings(HttpAppApi api)
    {
        _deviceApi = api;
        EnsureDeviceSettings();
    }

    private void EnsureDeviceSettings()
    {
        if (DeviceSettings is not null || _deviceApi is null || _contextManager is null) return;
        DeviceSettings = new DeviceSettingsViewModel(_deviceApi, _contextManager, _lifetime.Token);
        if (_networkSync is not null) DeviceSettings.UpdateRegistrations(_networkSync.Service.Registrations);
        if (_directMessageService is { } directMessages) DeviceSettings.SetDirectMessages(directMessages);
        OnPropertyChanged(nameof(DeviceSettings));
    }

    public bool IsDevicesSettingsTab => SettingsTab == "devices";
}
