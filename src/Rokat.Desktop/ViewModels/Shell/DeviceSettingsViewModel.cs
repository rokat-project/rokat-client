using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.DirectMessages;
using Rokat.Client.Application.Network;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Avalonia.Threading;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Manages registered devices and requests history from other devices on the selected server.</summary>
public sealed partial class DeviceSettingsViewModel : ObservableObject, IDisposable
{
    private readonly ITextChannelApi _api;
    private readonly ServerContextManager _contexts;
    private DirectMessageService? _directMessages;
    private readonly Func<ServerContext, HistorySyncStatus>? _readHistoryStatus;
    private readonly CancellationToken _lifetime;
    private readonly Dictionary<ServerContextKey, (TextValue Message, IDisposable Lifetime)> _serverActionResults = [];
    private readonly Dictionary<ServerContextKey, FailedDeviceAction> _failedActions = [];
    private ServerContextEntry? _pendingActionContext;
    private string? _pendingActionSession;
    private int _refreshGeneration;
    private bool _disposed;
    private int _busyOperations;
    private int _deviceRefreshOperations;
    private readonly DeviceRegistrationProjection _registrations = new();

    [ObservableProperty] public partial ServerContextEntry? SelectedContext { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(DeviceCopyError))]
    public partial object? DeviceCopyEvent { get; private set; }
    public string? DeviceCopyError => DeviceCopyEvent is null ? null : Strings.Get("DevicesCopyFailed");
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDeviceNameError))]
    public partial string? DeviceNameDraft { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDeviceNameError))]
    private partial bool DeviceNameValidationRequested { get; set; }

    public bool ShowDeviceNameError => DeviceNameValidationRequested && string.IsNullOrWhiteSpace(DeviceNameDraft);
    [ObservableProperty] public partial DeviceDto? SelectedDevice { get; set; }
    [NotifyCanExecuteChangedFor(nameof(RenameCommand))]
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial bool IsRefreshingDevices { get; private set; }
    [NotifyCanExecuteChangedFor(nameof(RenameCommand))]
    [ObservableProperty] public partial bool IsRenameEditing { get; private set; }
    [NotifyCanExecuteChangedFor(nameof(ConfirmDeviceActionCommand))]
    [ObservableProperty] public partial DeviceDto? PendingDeviceRevoke { get; private set; }
    [NotifyCanExecuteChangedFor(nameof(ConfirmDeviceActionCommand))]
    [ObservableProperty] public partial bool IsConfirmingOtherDevices { get; private set; }
    [ObservableProperty] public partial string? DeviceActionStatus { get; private set; }
    [ObservableProperty] public partial HistorySyncStatus HistoryStatus { get; private set; } = new(HistorySyncStage.Waiting);

    public ObservableCollection<DeviceDto> Devices { get; } = [];
    public ObservableCollection<DeviceServerStatus> ServerStatuses { get; } = [];
    public bool HasDevices => Devices.Count > 0;
    public bool ShowDeviceInfo => SelectedDevice is not null && !IsRenameEditing;
    public string? RegisteredElsewhere
    {
        get
        {
            if (SelectedContext is not { } server || SelectedDevice is not { } device) return null;
            return _registrations.Describe(server.InstanceId, device.DeviceId, Contexts);
        }
    }

    internal void UpdateRegistrations(IReadOnlyList<NetworkRegistration> registrations)
    {
        if (!_registrations.Update(registrations)) return;
        OnPropertyChanged(nameof(RegisteredElsewhere));
    }

    public bool HasNoDevices => Devices.Count == 0 && !IsRefreshingDevices && CanManageDevices &&
                                DeviceActionEvent?.ResourceKey != "DeviceLoadFailed";
    public IReadOnlyList<ServerContextEntry> Contexts => _contexts.Contexts;
    [ObservableProperty] public partial bool ShowServerSelector { get; private set; }
    public bool CanManageDevices => SelectedContext is { IsConnected: true, Context.SessionToken: not null };
    public bool CanOfferDisconnectOthers => CanManageDevices &&
                                            (Contexts.Count > 1 || !HasDevices || Devices.Any(device => !device.IsCurrent));
    public bool CanDisconnectSelected => SelectedDevice is { IsCurrent: false };
    public bool HasRetryableDeviceAction => SelectedContext is { IsConnected: true, Context.SessionToken: not null } selected &&
                                           _failedActions.TryGetValue(selected.Key, out var failed) &&
                                           failed.UserId == selected.UserId && failed.DeviceId == selected.Context.DeviceId;
    public TextValue? DeviceActionEvent => SelectedContext is { } entry
        ? _serverActionResults.GetValueOrDefault(entry.Key).Message
        : null;
    public bool IsDeviceActionError => IsFailedResult(DeviceActionEvent?.ResourceKey);
    public bool IsDeviceActionWaiting => DeviceActionEvent?.ResourceKey == "DeviceServerWaiting";
    public bool HasPendingConfirmation => PendingDeviceRevoke is not null || IsConfirmingOtherDevices;
    public bool HasSelectedDeviceServers => ServerStatuses.Any(item => item.IsSelected);
    public bool HasPendingDeviceRevoke => PendingDeviceRevoke is not null;
    public TextValue HistoryStatusText => !CanManageDevices ? TextValue.Resource("DeviceHistoryConnectFirst") : HistoryStatus.Stage switch
    {
        HistorySyncStage.Completed => TextValue.Format(TextValue.Resource("DeviceHistoryCompleted"),
            HistoryStatus.Source ?? "—"),
        HistorySyncStage.Transferring => TextValue.Format(TextValue.Resource("DeviceHistoryProgress"),
            HistoryStatus.Received, HistoryStatus.Total),
        HistorySyncStage.Failed => TextValue.Resource(HistoryStatus.Reason switch
        {
            HistorySyncFailure.Verification => "DeviceHistoryFailedVerification",
            HistorySyncFailure.Storage => "DeviceHistoryFailedStorage",
            _ => "DeviceHistoryFailedConnection"
        }),
        _ => TextValue.Resource("DeviceHistoryWaiting")
    };

    public DeviceSettingsViewModel(ITextChannelApi api, ServerContextManager contexts, CancellationToken lifetime)
        : this(api, contexts, lifetime, null)
    {
    }

    internal DeviceSettingsViewModel(ITextChannelApi api, ServerContextManager contexts, CancellationToken lifetime,
        Func<ServerContext, HistorySyncStatus>? readHistoryStatus)
    {
        _readHistoryStatus = readHistoryStatus;
        _api = api;
        _contexts = contexts;
        _lifetime = lifetime;
        UpdateServerSelection();
        _contexts.PropertyChanged += OnContextsChanged;
        _contexts.ContextAdded += OnContextAdded;
        _contexts.ContextRemoved += OnContextRemoved;
        foreach (var entry in _contexts.Contexts) entry.PropertyChanged += OnConnectionStateChanged;
        UpdateServerStatuses();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(IsBusy) or nameof(IsRefreshingDevices):
                OnPropertyChanged(nameof(HasNoDevices));
                break;
            case nameof(HasDevices) or nameof(Contexts):
                OnPropertyChanged(nameof(CanOfferDisconnectOthers));
                break;
            case nameof(CanManageDevices):
                OnPropertyChanged(nameof(CanOfferDisconnectOthers));
                OnPropertyChanged(nameof(HistoryStatusText));
                break;
            case nameof(IsRenameEditing):
                OnPropertyChanged(nameof(ShowDeviceInfo));
                break;
            case nameof(PendingDeviceRevoke):
                OnPropertyChanged(nameof(HasPendingConfirmation));
                OnPropertyChanged(nameof(HasPendingDeviceRevoke));
                break;
            case nameof(IsConfirmingOtherDevices):
                OnPropertyChanged(nameof(HasPendingConfirmation));
                break;
        }

        base.OnPropertyChanged(e);
    }

    public void ReportDeviceIdCopy(bool succeeded) => DeviceCopyEvent = succeeded ? null : new object();

    partial void OnSelectedContextChanged(ServerContextEntry? value)
    {
        Interlocked.Increment(ref _refreshGeneration);
        CancelDeviceAction();
        SelectedDevice = null;
        OnPropertyChanged(nameof(CanManageDevices));
        Devices.Clear();
        OnPropertyChanged(nameof(HasDevices));
        OnPropertyChanged(nameof(HasNoDevices));
        UpdateSelectedServerStatus();
        UpdateServerStatuses();
        NotifyRetryableAction();
        RefreshHistoryStatus();
        _ = RefreshAsync();
    }

    private void OnConnectionStateChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(ServerContextEntry.IsActive)) return;
        var previous = SelectedContext;
        UpdateServerSelection();
        if (!ReferenceEquals(sender, previous) || !ReferenceEquals(sender, SelectedContext)) return;

        Interlocked.Increment(ref _refreshGeneration);
        CancelDeviceAction();
        SelectedDevice = null;
        OnPropertyChanged(nameof(CanManageDevices));
        OnPropertyChanged(nameof(HasNoDevices));
        NotifyRetryableAction();
        Devices.Clear();
        OnPropertyChanged(nameof(HasDevices));
        RefreshHistoryStatus();
        _ = RefreshAsync();
    }

    partial void OnSelectedDeviceChanged(DeviceDto? value)
    {
        IsRenameEditing = false;
        DeviceCopyEvent = null;
        DeviceNameDraft = value?.Name;
        OnPropertyChanged(nameof(CanDisconnectSelected));
        OnPropertyChanged(nameof(RegisteredElsewhere));
        OnPropertyChanged(nameof(ShowDeviceInfo));
    }

    private void OnContextAdded(object? sender, ServerContextEntry entry)
    {
        entry.PropertyChanged += OnConnectionStateChanged;
        UpdateServerSelection();
    }

    private void OnContextRemoved(object? sender, ServerContextEntry entry)
    {
        entry.PropertyChanged -= OnConnectionStateChanged;
        UpdateServerSelection();
    }

    private void UpdateServerSelection()
    {
        var connected = Contexts.Where(entry => entry.IsConnected).Take(2).ToArray();
        ShowServerSelector = connected.Length > 1;
        if (connected.Length == 1)
            SelectedContext = connected[0];
        else if (SelectedContext is null || !Contexts.Contains(SelectedContext))
            SelectedContext = _contexts.ActiveContext;
    }

    private void OnContextsChanged(object? sender, PropertyChangedEventArgs args)
    {
        OnPropertyChanged(nameof(Contexts));
        OnPropertyChanged(nameof(RegisteredElsewhere));
        UpdateServerSelection();
        UpdateServerStatuses();
        NotifyRetryableAction();
    }

    public void SetDirectMessages(DirectMessageService service)
    {
        if (_directMessages is not null) _directMessages.Changed -= OnHistoryChanged;
        _directMessages = service;
        _directMessages.Changed += OnHistoryChanged;
        RefreshHistoryStatus();
    }

    private void OnHistoryChanged() => Dispatcher.UIThread.Post(RefreshHistoryStatus);

    private void RefreshHistoryStatus()
    {
        HistoryStatus = SelectedContext is { IsConnected: true } entry
            ? _directMessages?.GetHistorySyncStatus(entry.Context) ?? _readHistoryStatus?.Invoke(entry.Context) ??
              new HistorySyncStatus(HistorySyncStage.Waiting)
            : new HistorySyncStatus(HistorySyncStage.Waiting);
        OnPropertyChanged(nameof(HistoryStatusText));
    }

    [RelayCommand]
    private void SyncHistory()
    {
        if (SelectedContext is { IsConnected: true } entry && _directMessages is { } service)
            service.RequestHistorySync(entry.Context);
        RefreshHistoryStatus();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (!CanManageDevices || SelectedContext is not { Context.SessionToken: { } token } context) return;
        var selectedKey = context.Key;
        var generation = Volatile.Read(ref _refreshGeneration);
        if (Interlocked.Increment(ref _deviceRefreshOperations) == 1) IsRefreshingDevices = true;
        BeginBusy();
        try
        {
            var result = await _api.GetDevicesAsync(context.ServerAddress, token, _lifetime)
                .ConfigureAwait(true);
            if (!IsCurrentSelection(context, selectedKey, token, generation)) return;
            var selected = SelectedDevice?.DeviceId;
            var draft = IsRenameEditing ? DeviceNameDraft : null;
            for (var index = 0; index < result.Devices.Count; index++)
            {
                var device = result.Devices[index];
                if (index >= Devices.Count) Devices.Add(device);
                else if (Devices[index] != device) Devices[index] = device;
            }
            while (Devices.Count > result.Devices.Count) Devices.RemoveAt(Devices.Count - 1);
            if (selected is not null)
            {
                SelectedDevice = Devices.FirstOrDefault(device => device.DeviceId == selected);
                if (draft is not null && SelectedDevice is not null)
                {
                    DeviceNameDraft = draft;
                    IsRenameEditing = true;
                }
            }
            OnPropertyChanged(nameof(HasDevices));
            OnPropertyChanged(nameof(HasNoDevices));
            if (DeviceActionEvent?.ResourceKey == "DeviceLoadFailed")
                ClearResult(selectedKey);
            UpdateSelectedServerStatus();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch
        {
            if (IsCurrentSelection(context, selectedKey, token, generation))
            {
                SetResult(selectedKey, "DeviceLoadFailed");
                UpdateSelectedServerStatus();
                UpdateServerStatuses();
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref _deviceRefreshOperations) == 0) IsRefreshingDevices = false;
            EndBusy();
        }
    }

    [RelayCommand(CanExecute = nameof(CanRenameSelected))]
    private async Task RenameAsync(DeviceDto? requestedDevice = null)
    {
        if (requestedDevice is not null) SelectedDevice = requestedDevice;
        DeviceNameValidationRequested = true;
        if (!CanManageDevices || SelectedContext?.Context.SessionToken is not { } token || SelectedDevice is null ||
            string.IsNullOrWhiteSpace(DeviceNameDraft)) return;
        var context = SelectedContext;
        var device = SelectedDevice;
        var name = DeviceNameDraft.Trim();
        await RunDeviceActionAsync(context, token, null, null,
            () => _api.RenameDeviceAsync(context.ServerAddress, token, device.DeviceId,
                new RenameDeviceRequest(Guid.NewGuid(), name), _lifetime));
        if (DeviceActionEvent?.ResourceKey == "DeviceActionCompleted") IsRenameEditing = false;
    }

    private bool CanRenameSelected() => !IsBusy && CanManageDevices && IsRenameEditing && SelectedDevice is not null;

    [RelayCommand]
    private void BeginRename(DeviceDto? requestedDevice = null)
    {
        DeviceNameValidationRequested = false;
        if (requestedDevice is not null) SelectedDevice = requestedDevice;
        if (CanManageDevices && SelectedDevice is not null) IsRenameEditing = true;
    }

    [RelayCommand]
    private void CancelRename()
    {
        DeviceNameValidationRequested = false;
        DeviceNameDraft = SelectedDevice?.Name;
        IsRenameEditing = false;
    }

    [RelayCommand]
    private async Task RetryDeviceActionAsync()
    {
        if (!CanManageDevices || SelectedContext is not { Context.SessionToken: { } token } context ||
            !_failedActions.TryGetValue(context.Key, out var failed) || failed.UserId != context.UserId ||
            failed.DeviceId != context.Context.DeviceId) return;
        switch (failed.Kind)
        {
            case DeviceActionKind.RevokeDevice when failed.TargetDeviceId is { } deviceId:
                await RunDeviceActionAsync(context, token, failed.Kind, deviceId,
                    () => _api.DisconnectDeviceAsync(context.ServerAddress, token, deviceId, _lifetime));
                break;
            case DeviceActionKind.RevokeOthers:
                await RunDeviceActionAsync(context, token, failed.Kind, null,
                    () => _api.DisconnectOtherDevicesAsync(context.ServerAddress, token, _lifetime));
                break;
            default:
                return;
        }
    }

    // Keep both confirmation commands asynchronous so binding failures and cancellation
    // are reported through the relay command's ExecutionTask even before a request is sent.
    [RelayCommand]
    private async Task DisconnectAsync(DeviceDto? requestedDevice = null)
    {
        if (requestedDevice is not null) SelectedDevice = requestedDevice;
        if (CanDisconnectSelected && SelectedContext is { Context.SessionToken: { } token } context)
        {
            _pendingActionContext = context;
            _pendingActionSession = token;
            PendingDeviceRevoke = SelectedDevice;
        }
    }

    [RelayCommand]
    private async Task DisconnectOthersAsync()
    {
        if (CanManageDevices && SelectedContext is { Context.SessionToken: { } token } context)
        {
            CancelDeviceAction();
            _pendingActionContext = context;
            _pendingActionSession = token;
            IsConfirmingOtherDevices = true;
        }
    }

    private bool CanConfirmDeviceAction() =>
        _pendingActionContext is { IsConnected: true, Context.SessionToken: { } token } context &&
        ReferenceEquals(SelectedContext, context) && token == _pendingActionSession &&
        (PendingDeviceRevoke is { IsCurrent: false } ||
         PendingDeviceRevoke is null && IsConfirmingOtherDevices && HasSelectedDeviceServers);

    [RelayCommand(CanExecute = nameof(CanConfirmDeviceAction))]
    private async Task ConfirmDeviceActionAsync()
    {
        if (!CanConfirmDeviceAction() || _pendingActionContext is not { } context ||
            context.Context.SessionToken is not { } token) return;
        var target = PendingDeviceRevoke;
        var revokeOthers = IsConfirmingOtherDevices;
        if (!revokeOthers && (target is null || target.IsCurrent)) return;
        PendingDeviceRevoke = null;
        OnPropertyChanged(nameof(HasPendingDeviceRevoke));
        IsConfirmingOtherDevices = false;
        _pendingActionContext = null;
        _pendingActionSession = null;
        if (revokeOthers)
            await RunDisconnectOthersAsync();
        else
            await RunDeviceActionAsync(context, token, DeviceActionKind.RevokeDevice, target!.DeviceId,
                () => _api.DisconnectDeviceAsync(context.ServerAddress, token, target.DeviceId, _lifetime));
    }

    [RelayCommand]
    private void CancelDeviceAction()
    {
        PendingDeviceRevoke = null;
        _pendingActionContext = null;
        _pendingActionSession = null;
        OnPropertyChanged(nameof(HasPendingDeviceRevoke));
        IsConfirmingOtherDevices = false;
    }

    private async Task RunDeviceActionAsync(ServerContextEntry context, string token, DeviceActionKind? kind,
        Guid? deviceId, Func<Task> action)
    {
        var key = context.Key;
        bool succeeded;
        BeginBusy();
        try { succeeded = await ExecuteDeviceActionAsync(context, kind, deviceId, action).ConfigureAwait(true); }
        finally { EndBusy(); }
        UpdateServerStatuses();
        if (SelectedContext?.Key == key) UpdateSelectedServerStatus();
        NotifyRetryableAction();
        if (succeeded && IsCurrentSelection(context, key, token, Volatile.Read(ref _refreshGeneration)))
            await RefreshAsync();
    }

    private async Task RunDisconnectOthersAsync()
    {
        var selectedTargets = ServerStatuses.Where(status => status.IsSelected).Select(status => status.Key).ToHashSet();
        var targets = _contexts.Contexts.Where(entry => selectedTargets.Contains(entry.Key)).ToArray();
        if (targets.Length == 0) return;
        var succeeded = new HashSet<ServerContextKey>();
        BeginBusy();
        try
        {
            foreach (var entry in targets)
            {
                if (_lifetime.IsCancellationRequested) break;
                if (!entry.IsConnected || entry.Context.SessionToken is not { } token)
                {
                    _failedActions[entry.Key] = new FailedDeviceAction(entry.UserId, entry.Context.DeviceId,
                        DeviceActionKind.RevokeOthers, null);
                    SetResult(entry.Key, "DeviceServerWaiting");
                    continue;
                }
                if (await ExecuteDeviceActionAsync(entry, DeviceActionKind.RevokeOthers, null,
                        () => _api.DisconnectOtherDevicesAsync(entry.ServerAddress, token, _lifetime))
                    .ConfigureAwait(true))
                    succeeded.Add(entry.Key);
            }
        }
        finally { EndBusy(); }
        UpdateServerStatuses();
        UpdateSelectedServerStatus();
        NotifyRetryableAction();
        if (SelectedContext is { } selected && succeeded.Contains(selected.Key) &&
            selected.Context.SessionToken is { } selectedToken &&
            IsCurrentSelection(selected, selected.Key, selectedToken, Volatile.Read(ref _refreshGeneration)))
            await RefreshAsync();
    }

    private async Task<bool> ExecuteDeviceActionAsync(ServerContextEntry context,
        DeviceActionKind? kind, Guid? deviceId, Func<Task> action)
    {
        var key = context.Key;
        try
        {
            await action().ConfigureAwait(true);
            if (kind is not null) _failedActions.Remove(key);
            SetResult(key, "DeviceActionCompleted");
            return true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { return false; }
        catch
        {
            if (kind is { } retryKind)
                _failedActions[key] = new FailedDeviceAction(context.UserId, context.Context.DeviceId, retryKind, deviceId);
            SetResult(key, "UiActionConnectionFailed");
            return false;
        }
    }

    private void NotifyRetryableAction() => OnPropertyChanged(nameof(HasRetryableDeviceAction));

    private static bool IsFailedResult(string? resource) => resource is "DeviceLoadFailed" or "UiActionConnectionFailed";

    private void SetResult(ServerContextKey key, string resource)
    {
        if (_disposed) return;
        ClearResult(key);
        var message = TextValue.Resource(resource);
        var lifetime = StatusLifetime.Track(message, () => ClearResult(key), IsFailedResult(resource));
        _serverActionResults[key] = (message, lifetime);
    }

    private void ClearResult(ServerContextKey key)
    {
        if (!_serverActionResults.Remove(key, out var result)) return;
        result.Lifetime.Dispose();
        if (SelectedContext?.Key == key) UpdateSelectedServerStatus();
        UpdateServerStatuses();
    }

    private string? ResultText(ServerContextKey key) => _serverActionResults.TryGetValue(key, out var result)
        ? Strings.Get(result.Message.ResourceKey!)
        : null;

    private void UpdateSelectedServerStatus()
    {
        DeviceActionStatus = SelectedContext is { } entry ? ResultText(entry.Key) : null;
        OnPropertyChanged(nameof(DeviceActionEvent));
        OnPropertyChanged(nameof(IsDeviceActionError));
        OnPropertyChanged(nameof(IsDeviceActionWaiting));
        OnPropertyChanged(nameof(HasNoDevices));
    }

    private void UpdateServerStatuses()
    {
        foreach (var entry in _contexts.Contexts)
        {
            var status = ResultText(entry.Key) ??
                         (entry.IsConnected ? Strings.Get("UiConnected") : Strings.Get("DeviceServerWaiting"));
            var existing = ServerStatuses.FirstOrDefault(item => item.Key == entry.Key);
            if (existing is null)
            {
                existing = new DeviceServerStatus(entry.Key, entry.ServerName, status);
                existing.PropertyChanged += OnServerStatusPropertyChanged;
                ServerStatuses.Add(existing);
            }
            else
            {
                existing.Status = status;
            }
        }

        var currentKeys = _contexts.Contexts.Select(entry => entry.Key).ToHashSet();
        foreach (var obsolete in ServerStatuses.Where(item => !currentKeys.Contains(item.Key)).ToArray())
        {
            obsolete.PropertyChanged -= OnServerStatusPropertyChanged;
            ServerStatuses.Remove(obsolete);
        }
        OnPropertyChanged(nameof(HasSelectedDeviceServers));
        ConfirmDeviceActionCommand.NotifyCanExecuteChanged();
    }

    private void OnServerStatusPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(DeviceServerStatus.IsSelected) or null or "")) return;

        OnPropertyChanged(nameof(HasSelectedDeviceServers));
        ConfirmDeviceActionCommand.NotifyCanExecuteChanged();
    }

    private bool IsCurrentSelection(ServerContextEntry context, ServerContextKey key, string token, int generation) =>
        !_disposed && generation == Volatile.Read(ref _refreshGeneration) &&
        ReferenceEquals(SelectedContext, context) && context.Key == key && context.IsConnected &&
        context.Context.SessionToken == token;

    private void BeginBusy()
    {
        if (Interlocked.Increment(ref _busyOperations) == 1) IsBusy = true;
    }

    private void EndBusy()
    {
        if (Interlocked.Decrement(ref _busyOperations) > 0) return;

        Interlocked.Exchange(ref _busyOperations, 0);
        IsBusy = false;
    }

    private enum DeviceActionKind { RevokeDevice, RevokeOthers }

    private sealed record FailedDeviceAction(Guid UserId, Guid DeviceId, DeviceActionKind Kind, Guid? TargetDeviceId);

    public void Dispose()
    {
        _disposed = true;
        foreach (var result in _serverActionResults.Values) result.Lifetime.Dispose();
        _serverActionResults.Clear();
        Interlocked.Increment(ref _refreshGeneration);
        _contexts.PropertyChanged -= OnContextsChanged;
        _contexts.ContextAdded -= OnContextAdded;
        _contexts.ContextRemoved -= OnContextRemoved;
        foreach (var entry in _contexts.Contexts) entry.PropertyChanged -= OnConnectionStateChanged;
        foreach (var status in ServerStatuses)
            status.PropertyChanged -= OnServerStatusPropertyChanged;
        if (_directMessages is not null) _directMessages.Changed -= OnHistoryChanged;
    }
}
