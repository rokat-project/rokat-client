using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Preferences;
using Serilog;

namespace Rokat.Desktop.Notifications;

/// <summary>Stores one locally selected desktop notification position.</summary>
public enum DesktopNotificationPosition
{
    BottomRight,
    BottomLeft,
    TopRight,
    TopLeft
}

/// <summary>Pairs a notification corner with its localized display label.</summary>
public sealed record DesktopNotificationPositionOption(
    DesktopNotificationPosition Position,
    TextValue Label);

/// <summary>Pairs a per-device routing mode with its localized display label.</summary>
public sealed record DeviceNotificationModeOption(DeviceNotificationMode Mode, TextValue Label);

/// <summary>Edits and persists desktop notification appearance and event sound volume.</summary>
public sealed partial class DesktopNotificationSettingsViewModel : ObservableObject
{
    private readonly DesktopNotificationPreferences _preferences = DesktopNotificationPreferences.Load();
    private readonly DesktopAudioPreferences _audioPreferences;
    private Action<DeviceNotificationMode, Guid?>? _saveRoutingMode;
    private DeviceNotificationMode _mode = DeviceNotificationMode.ActiveDeviceOnly;
    private DeviceDto? _destination;
    private bool _refreshing;
    private bool _routingSaveFailed;

    [ObservableProperty]
    public partial bool HasRoutingServer { get; internal set; } = true;

    [ObservableProperty]
    public partial bool CanEditRouting { get; set; } = true;

    public bool RoutingSaveFailed
    {
        get => _routingSaveFailed;
        set
        {
            if (value)
            {
                if (_routingSaveFailed)
                {
                    RoutingError = null;
                    OnPropertyChanged(nameof(RoutingError));
                }
                _routingSaveFailed = true;
                OnPropertyChanged();
                RoutingError = TextValue.Resource("DeviceNotificationsSaveFailed");
                OnPropertyChanged(nameof(RoutingError));
                return;
            }

            if (!SetProperty(ref _routingSaveFailed, false)) return;
            RoutingError = null;
            OnPropertyChanged(nameof(RoutingError));
        }
    }

    public TextValue? RoutingError { get; private set; }

    internal void ShowRoutingReadFailure()
    {
        _routingSaveFailed = true;
        RoutingError = TextValue.Resource("DeviceNotificationsReadFailed");
        OnPropertyChanged(nameof(RoutingError));
    }

    [RelayCommand]
    private void DismissRoutingError() => RoutingSaveFailed = false;

    public DesktopNotificationSettingsViewModel() : this(DesktopAudioPreferences.Load())
    {
    }

    internal DesktopNotificationSettingsViewModel(DesktopAudioPreferences audioPreferences,
        Action<DeviceNotificationMode>? saveRoutingMode = null)
    {
        _audioPreferences = audioPreferences;
        _saveRoutingMode = (mode, _) => saveRoutingMode?.Invoke(mode);
    }

    public IReadOnlyList<DesktopNotificationPositionOption> PositionOptions { get; } =
    [
        new(DesktopNotificationPosition.TopLeft, TextValue.Resource("DesktopNotificationsTopLeft")),
        new(DesktopNotificationPosition.TopRight, TextValue.Resource("DesktopNotificationsTopRight")),
        new(DesktopNotificationPosition.BottomLeft, TextValue.Resource("DesktopNotificationsBottomLeft")),
        new(DesktopNotificationPosition.BottomRight, TextValue.Resource("DesktopNotificationsBottomRight"))
    ];

    public IReadOnlyList<DeviceNotificationModeOption> RoutingModeOptions { get; private set; } =
        CreateRoutingOptions(false, false);

    private static DeviceNotificationModeOption[] CreateRoutingOptions(bool canChoose, bool disabled)
    {
        List<DeviceNotificationModeOption> options =
        [
            new(DeviceNotificationMode.ActiveDeviceOnly, TextValue.Resource("DeviceNotificationsActiveDevice")),
            new(DeviceNotificationMode.AllDevices, TextValue.Resource("DeviceNotificationsAllDevices")),
            new(DeviceNotificationMode.ThisDeviceOnly, TextValue.Resource(canChoose
                ? "DeviceNotificationsSelectedDevice" : "DeviceNotificationsThisDevice"))
        ];
        if (disabled)
            options.Add(new DeviceNotificationModeOption(DeviceNotificationMode.Disabled, TextValue.Resource("DeviceNotificationsDisabled")));
        return [.. options];
    }

    public IReadOnlyList<DeviceDto> RoutingDevices { get; private set; } = [];
    public bool ShowRoutingDevices => RoutingDevices.Count != 0 && _mode == DeviceNotificationMode.ThisDeviceOnly;

    internal void SetRoutingModeHandler(Action<DeviceNotificationMode, Guid?> handler) => _saveRoutingMode = handler;

    internal void ApplyRoutingModeFromServer(DeviceNotificationMode mode, IReadOnlyList<DeviceDto> devices,
        DeviceNotificationMode profileMode, Guid? selectedDeviceId = null)
    {
        _refreshing = true;
        try
        {
            RoutingDevices = devices.Count > 0 && devices.All(d => Enum.IsDefined(d.NotificationMode))
                ? devices : [];
            if (profileMode is DeviceNotificationMode.ActiveDeviceOnly or DeviceNotificationMode.AllDevices
                or DeviceNotificationMode.ThisDeviceOnly)
            {
                var mutedHere = mode == DeviceNotificationMode.Disabled &&
                    (profileMode != DeviceNotificationMode.ThisDeviceOnly ||
                     RoutingDevices.Any(device => device.IsCurrent && device.DeviceId == selectedDeviceId));
                _mode = mutedHere ? DeviceNotificationMode.Disabled : profileMode;
                _destination = _mode == DeviceNotificationMode.ThisDeviceOnly
                    ? RoutingDevices.FirstOrDefault(device => device.DeviceId == selectedDeviceId)
                    : null;
            }
            else
            {
                _destination = null;
                _mode = mode;
            }
            RoutingModeOptions = CreateRoutingOptions(RoutingDevices.Count > 0, _mode == DeviceNotificationMode.Disabled);
            OnPropertyChanged(nameof(RoutingModeOptions));
            OnPropertyChanged(nameof(SelectedRoutingMode));
            OnPropertyChanged(nameof(RoutingDevices));
            OnPropertyChanged(nameof(SelectedRoutingDevice));
            OnPropertyChanged(nameof(ShowRoutingDevices));
        }
        finally { _refreshing = false; }
    }

    public DeviceNotificationModeOption SelectedRoutingMode
    {
        get => RoutingModeOptions.First(option => option.Mode == _mode);
        set
        {
            if (_refreshing || !CanEditRouting || value is null || !RoutingModeOptions.Contains(value) ||
                _mode == value.Mode) return;
            _mode = value.Mode;
            _destination = null;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedRoutingDevice));
            OnPropertyChanged(nameof(ShowRoutingDevices));
            if (!ShowRoutingDevices) _saveRoutingMode?.Invoke(value.Mode, null);
        }
    }

    public DeviceDto? SelectedRoutingDevice
    {
        get => _destination;
        set
        {
            if (_refreshing || !CanEditRouting || !ShowRoutingDevices || value is null ||
                !RoutingDevices.Contains(value) || value.DeviceId == _destination?.DeviceId) return;
            _destination = value;
            OnPropertyChanged();
            _saveRoutingMode?.Invoke(DeviceNotificationMode.ThisDeviceOnly, value.DeviceId);
        }
    }

    public bool Enabled
    {
        get => _preferences.Enabled;
        set
        {
            if (_preferences.Enabled == value) return;
            _preferences.Enabled = value;
            _preferences.Save();
            OnPropertyChanged();
        }
    }

    public bool ShowMessageText
    {
        get => _preferences.ShowMessageText;
        set
        {
            if (_preferences.ShowMessageText == value) return;
            _preferences.ShowMessageText = value;
            _preferences.Save();
            OnPropertyChanged();
        }
    }

    public DesktopNotificationPositionOption SelectedPosition
    {
        get => PositionOptions.First(option => option.Position == _preferences.Position);
        set
        {
            if (value is null || !PositionOptions.Contains(value) || _preferences.Position == value.Position) return;
            _preferences.Position = value.Position;
            _preferences.Save();
            OnPropertyChanged();
            OnPropertyChanged(nameof(Position));
        }
    }

    public DesktopNotificationPosition Position => _preferences.Position;

    public double EventSoundVolume
    {
        get => _audioPreferences.EventSoundGainPercent;
        set
        {
            var normalized = DesktopAudioPreferences.NormalizeEventSoundGain(value);
            if (_audioPreferences.EventSoundGainPercent.Equals(normalized)) return;
            _audioPreferences.EventSoundGainPercent = normalized;
            _audioPreferences.Save();
            OnPropertyChanged();
        }
    }

    public bool PushToTalkSoundsEnabled
    {
        get => _audioPreferences.PushToTalkSoundsEnabled;
        set
        {
            if (_audioPreferences.PushToTalkSoundsEnabled == value) return;
            _audioPreferences.PushToTalkSoundsEnabled = value;
            _audioPreferences.Save();
            OnPropertyChanged();
        }
    }
}

/// <summary>Persists desktop notification preferences in the user's private application data.</summary>
internal sealed class DesktopNotificationPreferences
{
    private static string FilePath => DesktopDataDirectory.File("desktop-notification-display.json");

    public bool Enabled { get; set; } = true;
    public bool ShowMessageText { get; set; } = true;
    public DesktopNotificationPosition Position { get; set; } = DesktopNotificationPosition.BottomRight;

    public static DesktopNotificationPreferences Load()
    {
        var value = DesktopJsonFile.Read<DesktopNotificationPreferences>(FilePath,
            RokatDesktopJsonContext.Default.DesktopNotificationPreferences) ?? new DesktopNotificationPreferences();
        if (!Enum.IsDefined(value.Position)) value.Position = DesktopNotificationPosition.BottomRight;
        return value;
    }

    public void Save()
    {
        try
        {
            DesktopJsonFile.Write(FilePath, this, RokatDesktopJsonContext.Default.DesktopNotificationPreferences);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Logger.WriteSafeFailure(exception, "SaveDesktopNotificationPreferences");
        }
    }
}
