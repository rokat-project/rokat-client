namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Forwards cross-device notification routing settings to this server profile.</summary>
public sealed partial class TextChatViewModel
{
    public DeviceNotificationMode DeviceNotificationMode => _coordinator.DeviceNotificationMode;
    public bool IsNotificationDevice => _coordinator.IsNotificationDevice;

    internal event Action NotificationDevicesChanged
    {
        add => _coordinator.NotificationDevicesChanged += value;
        remove => _coordinator.NotificationDevicesChanged -= value;
    }

    internal Task<DeviceListResponse> ReadNotificationDevicesAsync(CancellationToken cancellationToken) =>
        _apis.Text.GetDevicesAsync(ServerAddress, _featureAccessToken, cancellationToken);

    internal async Task SetDeviceNotificationModeAsync(DeviceNotificationMode mode, Guid? targetDeviceId,
        CancellationToken cancellationToken)
    {
        await _coordinator.SetDeviceNotificationModeAsync(mode, targetDeviceId, cancellationToken);
        OnPropertyChanged(nameof(DeviceNotificationMode));
        OnPropertyChanged(nameof(IsNotificationDevice));
    }
}
