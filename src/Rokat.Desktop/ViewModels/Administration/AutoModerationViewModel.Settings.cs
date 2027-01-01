using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Applies the server-wide automoderation switch immediately and retains only confirmed state.</summary>
public sealed partial class AutoModerationViewModel
{
    private bool _applyingSettings;
    private bool _confirmedEnabled;
    private long _settingsVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeEnabled), nameof(SettingsStatus))]
    public partial bool IsSavingEnabled { get; private set; }

    [ObservableProperty] public partial bool AutoModEnabled { get; set; }

    internal Action<AutoModSettingsDto>? SettingsConfirmed { get; init; }

    public bool CanChangeEnabled => CanManage && !Busy && !IsSavingEnabled && _settingsVersion > 0;

    public TextValue SettingsStatus => TextValue.Resource(IsSavingEnabled
        ? "UiSaving"
        : _settingsVersion == 0
            ? "AutoModSwitchNotLoaded"
            : _confirmedEnabled
                ? "AutoModSwitchEnabled"
                : "AutoModSwitchDisabled");

    partial void OnAutoModEnabledChanged(bool value)
    {
        if (_applyingSettings) return;
        if (!CanChangeEnabled)
        {
            RestoreEnabledSwitch();
            return;
        }

        _ = ChangeEnabledAsync(value);
    }

    internal void ApplySettings(AutoModSettingsDto? settings)
    {
        if (_disposed || settings is null || settings.Version <= _settingsVersion) return;
        _settingsVersion = settings.Version;
        _confirmedEnabled = settings.Enabled;
        RestoreEnabledSwitch();
        OnPropertyChanged(nameof(CanChangeEnabled));
        OnPropertyChanged(nameof(SettingsStatus));
    }

    private void ApplyConfirmedSettings(AutoModSettingsDto? settings)
    {
        if (_disposed || settings is null) return;
        ApplySettings(settings);
        SettingsConfirmed?.Invoke(settings);
    }

    private void RestoreEnabledSwitch()
    {
        _applyingSettings = true;
        try
        {
            AutoModEnabled = _confirmedEnabled;
        }
        finally
        {
            _applyingSettings = false;
        }
    }

    private async Task ChangeEnabledAsync(bool enabled)
    {
        IsSavingEnabled = true;
        Status = string.Empty;
        StatusIsError = false;
        var request = new UpdateAutoModSettingsRequest(Guid.NewGuid(), _settingsVersion, enabled);
        try
        {
            var result = await ExecuteAsync((api, address, token, ct) => api.UpdateAutoModSettingsAsync(address,
                token, request, ct));
            ApplyConfirmedSettings(result);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (_disposed) return;
            _logger.WriteSafeFailure(error, "AutoMod settings update");
            RestoreEnabledSwitch();
            try
            {
                var catalog = await ExecuteAsync((api, address, token, ct) =>
                    api.GetAutoModCatalogAsync(address, token, ct));
                if (_disposed) return;
                ApplyConfirmedSettings(catalog.Settings);
                if (_confirmedEnabled == enabled) return;
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception refreshError)
            {
                _logger.WriteSafeFailure(refreshError, "AutoMod settings refresh");
            }

            if (!_disposed)
            {
                StatusIsError = true;
                Status = TextValue.Resource("AutoModSwitchFailed");
            }
        }
        finally
        {
            if (!_disposed) IsSavingEnabled = false;
        }
    }
}
