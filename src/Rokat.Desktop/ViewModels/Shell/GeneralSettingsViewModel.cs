using System.Security;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Application.DirectMessages;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Preferences;
using Rokat.Platform.Windows.Shell;
using Rokat.PortableUpdate;
using Serilog;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Supplies the visible translation to keyboard search and the ComboBox automation peer.</summary>
public sealed record WindowCloseBehaviorOption(TextValue Label)
{
    public override string ToString() => LocalizationService.Current.Render(Label);
}

/// <summary>Applies client preferences and handles local cache and chat cleanup.</summary>
public sealed partial class GeneralSettingsViewModel : ObservableObject
{
    private readonly DesktopShellPreferences _preferences;
    private readonly ILogger _logger;
    private readonly DirectMessageService? _directMessages;
    private readonly CancellationToken _lifetime;

    internal GeneralSettingsViewModel(DesktopShellPreferences preferences, ILogger logger,
        DirectMessageService? directMessages, CancellationToken lifetime)
    {
        _preferences = preferences;
        _logger = logger;
        _directMessages = directMessages;
        _lifetime = lifetime;
    }

    public bool AutoConnectLastServer
    {
        get => _preferences.AutoConnectLastServer;
        set
        {
            if (_preferences.AutoConnectLastServer == value) return;
            _preferences.AutoConnectLastServer = value;
            _preferences.Save();
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<WindowCloseBehaviorOption> WindowCloseBehaviorOptions { get; } =
        [new(TextValue.Resource("WindowCloseBehaviorTray")), new(TextValue.Resource("WindowCloseBehaviorExit"))];

    public int WindowCloseBehaviorIndex
    {
        get => _preferences.CloseApplicationOnWindowClose ? 1 : 0;
        set
        {
            if (value is not (0 or 1) || WindowCloseBehaviorIndex == value) return;
            _preferences.CloseApplicationOnWindowClose = value == 1;
            _preferences.Save();
            OnPropertyChanged();
        }
    }

    public bool IsWindowsStartupSupported => OperatingSystem.IsWindows();

    [ObservableProperty] public partial bool LaunchAtWindowsStartup { get; private set; }
    [ObservableProperty] public partial bool CanChangeWindowsStartup { get; private set; }
    [ObservableProperty] public partial TextValue WindowsStartupStatusText { get; private set; } = string.Empty;

    [RelayCommand]
    private void DismissWindowsStartupStatus() => WindowsStartupStatusText = string.Empty;

    internal bool TrySetWindowsStartup(bool enabled)
    {
        if (LaunchAtWindowsStartup == enabled) return true;
        if (!CanChangeWindowsStartup) return false;

        WindowsStartupStatusText = string.Empty;
        try
        {
            WindowsStartupRegistration.SetRegistration(enabled,
                DesktopDataDirectory.IsCustom ? DesktopDataDirectory.Root : null,
                PortableUpdateEnvironment.GetLaunchPath());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException
                                             or InvalidOperationException)
        {
            _logger.WriteSafeFailure(exception, "SetWindowsStartup");
            WindowsStartupStatusText = TextValue.Resource(exception is PathTooLongException
                ? "WindowsStartupPathTooLong"
                : "WindowsStartupUpdateFailed");
            return false;
        }

        LaunchAtWindowsStartup = enabled;
        WindowsStartupStatusText = string.Empty;
        return true;
    }

    internal void RefreshWindowsStartupRegistration()
    {
        if (!IsWindowsStartupSupported) return;

        WindowsStartupStatusText = string.Empty;
        try
        {
            LaunchAtWindowsStartup = WindowsStartupRegistration.IsRegistered();
            CanChangeWindowsStartup = true;
            WindowsStartupStatusText = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            _logger.WriteSafeFailure(exception, "ReadWindowsStartup");
            CanChangeWindowsStartup = false;
            WindowsStartupStatusText = TextValue.Resource("WindowsStartupReadFailed");
        }
    }

    public bool PerformanceModeEnabled
    {
        get => _preferences.PerformanceModeEnabled;
        set
        {
            if (_preferences.PerformanceModeEnabled == value) return;
            _preferences.PerformanceModeEnabled = value;
            _preferences.Save();
            OnPropertyChanged();
            CacheStatusIsError = false;
            CacheStatusText = string.Empty;
            _ = ApplyCachePerformanceModeAsync(value);
        }
    }

    public bool UseCpuScreenProcessing
    {
        get => _preferences.UseCpuScreenProcessing;
        set
        {
            if (_preferences.UseCpuScreenProcessing == value) return;
            _preferences.UseCpuScreenProcessing = value;
            _preferences.Save();
            OnPropertyChanged();
        }
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ClearCacheCommand))]
    private partial bool IsClearingCache { get; set; }

    [ObservableProperty] public partial TextValue CacheStatusText { get; private set; } = string.Empty;
    [ObservableProperty] public partial bool CacheStatusIsError { get; private set; }

    [RelayCommand]
    private void DismissCacheStatus() => CacheStatusText = string.Empty;

    private async Task ApplyCachePerformanceModeAsync(bool enabled)
    {
        try
        {
            await ClientCache.Shared.SetPerformanceModeAsync(enabled);
        }
        catch (OperationCanceledException)
        {
            /* A simultaneous cache reset supersedes trimming. */
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "ApplyCachePerformanceMode");
            if (PerformanceModeEnabled == enabled)
            {
                CacheStatusIsError = true;
                CacheStatusText = TextValue.Resource("CacheUpdateFailed");
            }
        }
    }

    private bool CanClearCache()
    {
        return !IsClearingCache;
    }

    [RelayCommand(CanExecute = nameof(CanClearCache))]
    private async Task ClearCacheAsync()
    {
        IsClearingCache = true;
        CacheStatusIsError = false;
        CacheStatusText = TextValue.Resource("CacheClearing");
        try
        {
            await ClientCache.Shared.ClearAsync();
            CacheStatusText = TextValue.Resource("CacheCleared");
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "ClearClientCache");
            CacheStatusIsError = true;
            CacheStatusText = TextValue.Resource("CacheClearFailed");
        }
        finally
        {
            IsClearingCache = false;
        }
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmDeleteChatsCommand))]
    public partial bool IsDeleteChatsConfirmationVisible { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RequestDeleteChatsCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmDeleteChatsCommand))]
    private partial bool IsDeletingChats { get; set; }

    [ObservableProperty] public partial TextValue DeleteChatsStatusText { get; private set; } = string.Empty;
    [ObservableProperty] public partial bool DeleteChatsStatusIsError { get; private set; }

    [RelayCommand]
    private void DismissDeleteChatsStatus() => DeleteChatsStatusText = string.Empty;

    private bool CanRequestDeleteChats() =>
        _directMessages is not null && !_lifetime.IsCancellationRequested && !IsDeletingChats;

    [RelayCommand(CanExecute = nameof(CanRequestDeleteChats))]
    private void RequestDeleteChats()
    {
        if (!CanRequestDeleteChats()) return;
        DeleteChatsStatusText = string.Empty;
        DeleteChatsStatusIsError = false;
        IsDeleteChatsConfirmationVisible = true;
    }

    [RelayCommand]
    internal void CancelDeleteChats()
    {
        IsDeleteChatsConfirmationVisible = false;
    }

    private bool CanConfirmDeleteChats() => CanRequestDeleteChats() && IsDeleteChatsConfirmationVisible;

    [RelayCommand(CanExecute = nameof(CanConfirmDeleteChats))]
    private async Task ConfirmDeleteChatsAsync()
    {
        if (!CanConfirmDeleteChats() || _directMessages is null) return;
        IsDeleteChatsConfirmationVisible = false;
        IsDeletingChats = true;
        DeleteChatsStatusIsError = false;
        DeleteChatsStatusText = TextValue.Resource("DeleteChatsInProgress");
        try
        {
            await _directMessages.DeleteAllConversationsAsync(_lifetime);
            DeleteChatsStatusText = TextValue.Resource("DeleteChatsCompleted");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            DeleteChatsStatusText = string.Empty;
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "DeleteDirectChats");
            DeleteChatsStatusIsError = true;
            DeleteChatsStatusText = TextValue.Resource("DeleteChatsFailed");
        }
        finally
        {
            IsDeletingChats = false;
        }
    }
}
