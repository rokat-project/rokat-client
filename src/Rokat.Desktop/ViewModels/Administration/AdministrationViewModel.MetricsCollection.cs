using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Applies the metrics collection switch immediately and displays only server-confirmed results.</summary>
public sealed partial class AdministrationViewModel
{
    private bool _metricsCollectionLoaded;
    private bool _confirmedMetricsCollectionEnabled;
    private bool _applyingMetricsCollection;
    private long _metricsCollectionRevision;

    [ObservableProperty] public partial bool MetricsCollectionEnabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanChangeMetricsCollection), nameof(MetricsCollectionStatus))]
    public partial bool IsMetricsCollectionSaving { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMetricsCollectionError))]
    public partial TextValue MetricsCollectionError { get; private set; } = string.Empty;

    public bool HasMetricsCollectionError => !TextValue.IsEmpty(MetricsCollectionError);
    public bool CanManageMetricsCollection => CanViewDiagnostics && CanManageServerSettings;

    public bool CanChangeMetricsCollection => CanEdit && CanManageMetricsCollection &&
                                              _metricsCollectionLoaded && !IsMetricsCollectionSaving;

    public TextValue MetricsCollectionStatus => TextValue.Resource(IsMetricsCollectionSaving
        ? "AdminMetricsCollectionSaving"
        : !_metricsCollectionLoaded
            ? "AdminMetricsCollectionNotLoaded"
            : _confirmedMetricsCollectionEnabled
                ? "AdminMetricsCollectionEnabled"
                : "AdminMetricsCollectionDisabled");

    partial void OnMetricsCollectionEnabledChanged(bool value)
    {
        if (_applyingMetricsCollection) return;
        if (!CanChangeMetricsCollection)
        {
            RestoreMetricsCollectionSwitch();
            return;
        }

        _ = ChangeMetricsCollectionAsync(value);
    }

    private void ApplyMetricsCollectionState(ServerMetricsCurrentResponse current)
    {
        _metricsCollectionLoaded = true;
        _confirmedMetricsCollectionEnabled = current.CollectionEnabled;
        RestoreMetricsCollectionSwitch();
        OnPropertyChanged(nameof(CanChangeMetricsCollection));
        OnPropertyChanged(nameof(MetricsCollectionStatus));
    }

    private void RestoreMetricsCollectionSwitch()
    {
        _applyingMetricsCollection = true;
        try
        {
            MetricsCollectionEnabled = _confirmedMetricsCollectionEnabled;
        }
        finally
        {
            _applyingMetricsCollection = false;
        }
    }

    private async Task ChangeMetricsCollectionAsync(bool enabled)
    {
        IsMetricsCollectionSaving = true;
        MetricsCollectionError = string.Empty;
        _metricsCollectionRevision++;
        try
        {
            var current = await Client.ExecuteAsync((api, address, token, ct) =>
                    api.UpdateAdminMetricsCollectionAsync(address, token,
                        new UpdateServerMetricsCollectionRequest(Guid.NewGuid(), enabled), ct),
                _lifetime.Token);
            if (!_disposed) ApplyMetricsCollectionState(current);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "metrics collection update");
            if (_disposed) return;
            RestoreMetricsCollectionSwitch();
            try
            {
                var current = await Client.ExecuteAsync((api, address, token, ct) =>
                    api.GetAdminMetricsAsync(address, token, ct), _lifetime.Token);
                if (_disposed) return;
                ApplyMetricsCollectionState(current);
                if (current.CollectionEnabled == enabled) return;
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception refreshException)
            {
                _logger.WriteSafeFailure(refreshException, "metrics collection state refresh");
            }

            if (!_disposed) MetricsCollectionError = TextValue.Resource("AdminMetricsCollectionFailed");
        }
        finally
        {
            _metricsCollectionRevision++;
            if (!_disposed) IsMetricsCollectionSaving = false;
        }
    }
}
