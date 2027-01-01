using Avalonia.Threading;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.ViewModels.Chat;
using Serilog;

namespace Rokat.Desktop.Notifications;

/// <summary>Edits one server profile and discards late results after navigation or a session change.</summary>
internal sealed class NotificationRoutingEditor
{
    private readonly DesktopNotificationSettingsViewModel _settings;
    private readonly ILogger _logger;
    private readonly HashSet<TextChatViewModel> _saving = [];
    private TextChatViewModel? _chat;
    private DeviceNotificationMode? _lastMode;
    private CancellationTokenSource? _read;

    public NotificationRoutingEditor(DesktopNotificationSettingsViewModel settings, ILogger logger)
    {
        _settings = settings;
        _logger = logger;
        _settings.HasRoutingServer = false;
        _settings.CanEditRouting = false;
        _settings.SetRoutingModeHandler(Save);
    }

    public void Bind(TextChatViewModel? chat)
    {
        if (ReferenceEquals(_chat, chat) && _lastMode == chat?.DeviceNotificationMode) return;
        if (_chat is not null) _chat.NotificationDevicesChanged -= OnDevicesChanged;
        _chat = chat;
        _settings.HasRoutingServer = chat is not null;
        if (_chat is not null) _chat.NotificationDevicesChanged += OnDevicesChanged;
        _lastMode = chat?.DeviceNotificationMode;
        _read?.Cancel();
        _settings.CanEditRouting = false;
        _settings.RoutingSaveFailed = false;
        var initialMode = _lastMode ?? DeviceNotificationMode.ActiveDeviceOnly;
        _settings.ApplyRoutingModeFromServer(initialMode, [], initialMode);
        if (chat is not null && !_saving.Contains(chat)) _ = LoadAsync(chat);
    }

    private void OnDevicesChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_chat is { } chat && !_saving.Contains(chat))
            _ = LoadAsync(chat);
    });

    private async Task LoadAsync(TextChatViewModel chat)
    {
        _read?.Cancel();
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(chat.LifetimeToken);
        _read = operation;
        try
        {
            var response = await chat.ReadNotificationDevicesAsync(operation.Token);
            if (operation.IsCancellationRequested) return;
            _lastMode = chat.DeviceNotificationMode;
            var current = response.Devices.FirstOrDefault(device => device.IsCurrent);
            if (current is null || !Enum.IsDefined(current.NotificationMode) || !Enum.IsDefined(response.ProfileNotificationMode))
                throw new InvalidDataException("Notification routing is missing.");
            if (_settings.RoutingError?.ResourceKey == "DeviceNotificationsReadFailed") _settings.RoutingSaveFailed = false;
            _settings.ApplyRoutingModeFromServer(current.NotificationMode, response.Devices,
                response.ProfileNotificationMode, response.SelectedNotificationDeviceId);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (operation.IsCancellationRequested) return;
            _logger.WriteSafeFailure(error, "ReadNotificationDevices");
            _settings.ApplyRoutingModeFromServer(chat.DeviceNotificationMode, [], chat.DeviceNotificationMode);
            _settings.ShowRoutingReadFailure();
        }
        finally
        {
            if (ReferenceEquals(_read, operation))
            {
                _read = null;
                _settings.CanEditRouting = !operation.IsCancellationRequested && !_saving.Contains(chat);
            }
        }
    }

    private void Save(DeviceNotificationMode mode, Guid? target)
    {
        if (_chat is { } chat && _saving.Add(chat)) _ = SaveAsync(chat, mode, target);
    }

    private async Task SaveAsync(TextChatViewModel chat, DeviceNotificationMode mode, Guid? target)
    {
        _settings.CanEditRouting = false;
        _settings.RoutingSaveFailed = false;
        try
        {
            await chat.SetDeviceNotificationModeAsync(mode, target, chat.LifetimeToken);
        }
        catch (OperationCanceledException) when (chat.LifetimeToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            _logger.WriteSafeFailure(error, "SaveDeviceNotificationMode");
            if (ReferenceEquals(chat, _chat)) _settings.RoutingSaveFailed = true;
        }
        finally
        {
            _saving.Remove(chat);
            if (ReferenceEquals(chat, _chat) && !chat.LifetimeToken.IsCancellationRequested)
                await LoadAsync(chat);
        }
    }
}
