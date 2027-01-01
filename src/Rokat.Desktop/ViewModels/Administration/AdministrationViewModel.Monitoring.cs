using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Collections;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Maintains bounded performance history and file storage administration.</summary>
public sealed partial class AdministrationViewModel
{
    private readonly AdministrationFileLimits _fileLimits = new();
    private FileStorageUsageDto? _fileUsage;
    private readonly AdministrationMetricsHistory _metricsHistory = new();
    private bool _runtimeSettingsConfirmedForDiagnostics;
    private int _runtimeDiagnosticsMaximumRooms;
    private int _runtimeDiagnosticsMaximumPeers;
    private Func<CancellationToken, Action, Func<Stream, CancellationToken, Task>, Task>? _metricsDestinationPicker;
    [ObservableProperty] public partial bool AutoRefresh { get; set; } = true;
    [ObservableProperty] public partial TextValue CpuUsage { get; private set; } = "—";
    [ObservableProperty] public partial TextValue MemoryUsage { get; private set; } = "—";
    [ObservableProperty] public partial TextValue DiskAvailable { get; private set; } = "—";
    [ObservableProperty] public partial TextValue MonitoringUpdated { get; private set; } = string.Empty;
    [ObservableProperty] public partial TextValue MonitoringConfiguration { get; private set; } = string.Empty;
    [ObservableProperty] public partial TextValue VoiceRoomsCapacitySummary { get; private set; } = TextValue.Resource("AdminRuntimeMetricUnavailable");
    [ObservableProperty] public partial TextValue VoicePeersCapacitySummary { get; private set; } = TextValue.Resource("AdminRuntimeMetricUnavailable");
    [ObservableProperty] public partial TextValue VoiceRoomsCapacityObservedAt { get; private set; } = TextValue.Resource("AdminRuntimeMetricUnavailable");
    [ObservableProperty] public partial TextValue VoicePeersCapacityObservedAt { get; private set; } = TextValue.Resource("AdminRuntimeMetricUnavailable");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChartHistory), nameof(CanExportMetrics))]
    [NotifyCanExecuteChangedFor(nameof(ExportMetricsCommand))]
    public partial AdministrationFilterOption? ChartPeriod { get; set; }

    [ObservableProperty] public partial decimal MaximumFileMiB { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FileQuotaGiB))]
    public partial decimal FileQuotaMiB { get; set; }

    /// <summary>Shows the server quota in GiB while preserving the original byte count on unchanged input.</summary>
    public decimal FileQuotaGiB
    {
        get => FileQuotaMiB / 1024m;
        set
        {
            if (value != FileQuotaGiB) FileQuotaMiB = value * 1024m;
        }
    }

    [ObservableProperty] public partial TextValue FileUsage { get; private set; } = string.Empty;
    [ObservableProperty] public partial TextValue FileDiskUsage { get; private set; } = string.Empty;
    public ObservableCollection<AdministrationMetricItem> Metrics { get; } = [];
    private ObservableCollection<AdministrationUploadItem> FileUploads { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFileLimits))]
    public partial bool ShowFileUploads { get; private set; }

    public bool ShowFileLimits => !ShowFileUploads;

    public AdministrationListPager MetricPager { get; } = new();
    public AdministrationListPager UploadPager { get; } = new(5);

    public IEnumerable<AdministrationMetricItem> PagedMetrics =>
        FilteredMetrics.Skip(MetricPager.Offset).Take(MetricPager.PageSize);

    public IEnumerable<AdministrationUploadItem> PagedUploads =>
        FileUploads.Skip(UploadPager.Offset).Take(UploadPager.PageSize);

    public bool HasUploads => FileUploads.Count > 0;
    public int UploadCount => FileUploads.Count;

    public bool CanExportMetrics =>
        CanEdit && Client.CanOpenSection("diagnostics") && ChartHistory.Count > 0 && _metricsHistory.Process is not null &&
        _metricsDestinationPicker is not null;

    private bool CanViewMonitoring => Client.CanOpenSection("performance") || Client.CanOpenSection("diagnostics");

    public bool CanSaveFileSettings => CanEdit && Client.CanOpenSection("fileLimits") &&
                                       AreFileLimitsValid && HasFileLimitChanges;

    public TextValue FileLimitsHint =>
        TextValue.Resource(AreFileLimitsValid ? "AdminFormsUxFileLimitsHint" : "AdminFormsUxFileLimitsInvalid");

    private bool AreFileLimitsValid => AdministrationFileLimits.IsValid(MaximumFileMiB, FileQuotaMiB);

    private bool HasFileLimitChanges => _fileLimits.HasChanges(MaximumFileMiB, FileQuotaMiB);

    public IReadOnlyList<AdministrationFilterOption> ChartPeriods { get; } =
        [new("hour", "UiOneHour"), new("quarter", "UiFifteenMinutes"), new("all", "AdminAnyTime")];

    public IReadOnlyList<ServerMetricsSnapshotDto> ChartHistory =>
        _metricsHistory.ForPeriod(ChartPeriod?.Id, DateTimeOffset.Now);

    internal void SetMetricsDestinationPicker(
        Func<CancellationToken, Action, Func<Stream, CancellationToken, Task>, Task> picker)
    {
        if (_disposed || ReferenceEquals(_metricsDestinationPicker, picker)) return;
        _metricsDestinationPicker = picker;
        OnPropertyChanged(nameof(CanExportMetrics));
        ExportMetricsCommand.NotifyCanExecuteChanged();
    }

    internal void ClearMetricsDestinationPicker(
        Func<CancellationToken, Action, Func<Stream, CancellationToken, Task>, Task> picker)
    {
        if (!ReferenceEquals(_metricsDestinationPicker, picker)) return;
        _metricsDestinationPicker = null;
        OnPropertyChanged(nameof(CanExportMetrics));
        ExportMetricsCommand.NotifyCanExecuteChanged();
    }

    private async Task LoadMonitoringAsync()
    {
        _runtimeSettingsConfirmedForDiagnostics = false;
        if (CanManageServerSettings)
        {
            try { await RefreshRuntimeSettingsForDiagnosticsAsync(); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { throw; }
            catch (Exception exception) { _logger.WriteSafeFailure(exception, "ReadRuntimeCapacityForDiagnostics"); }
        }
        var collectionRevision = _metricsCollectionRevision;
        var current =
            await Client.ExecuteAsync((api, address, token, ct) => api.GetAdminMetricsAsync(address, token, ct),
                _lifetime.Token);
        if (_lifetime.IsCancellationRequested || !CanViewMonitoring)
        {
            Metrics.Clear();
            CpuUsage = MemoryUsage = DiskAvailable = "—";
            _metricsHistory.Clear();
            OnPropertyChanged(nameof(ChartHistory));
            return;
        }

        if (collectionRevision != _metricsCollectionRevision || IsMetricsCollectionSaving) return;
        ApplyMetricsCollectionState(current);
        MonitoringConfiguration = TextValue.Resource("AdminMetricsConfiguration", current.CollectionIntervalSeconds,
            current.RetentionDays);
        if (current.Snapshot is { } snapshot)
        {
            UpdateVoiceCapacityDiagnostics(
                snapshot.Metrics.FirstOrDefault(metric => metric.Name == "sfu.rooms"),
                snapshot.Metrics.FirstOrDefault(metric => metric.Name == "sfu.participants"));
            _metricsHistory.SelectProcess(snapshot.ProcessInstanceId);

            var selectedMetricName = SelectedChartMetric?.Name;
            var existingMetrics = Metrics.ToDictionary(metric => metric.Name);
            var nextMetrics = snapshot.Metrics.Select(reading =>
            {
                if (!existingMetrics.TryGetValue(reading.Name, out var item)) return new AdministrationMetricItem(reading);
                item.Update(reading);
                return item;
            });
            ObservableCollectionReconciler.Replace(Metrics, nextMetrics);
            if (existingMetrics.Count == 0 && Metrics.Count > 0)
                ShowProcessMetrics = Metrics.Any(IsProcessReading);
            SelectedChartMetric = Metrics.FirstOrDefault(metric => metric.Name == selectedMetricName)
                                  ?? Metrics.FirstOrDefault(metric => metric.Name == "storage.available_bytes")
                                  ?? Metrics.FirstOrDefault();
            CpuUsage = AdministrationMetricItem.Format(
                snapshot.Metrics.FirstOrDefault(metric => metric.Name == "process.cpu_percent"));
            MemoryUsage =
                AdministrationMetricItem.Format(
                    snapshot.Metrics.FirstOrDefault(metric => metric.Name == "process.working_set_bytes"));
            DiskAvailable =
                AdministrationMetricItem.Format(
                    snapshot.Metrics.FirstOrDefault(metric => metric.Name == "storage.available_bytes"));
            MonitoringUpdated = TextValue.Resource("UiUpdatedAt",
                TextValue.Raw("{0:g}", snapshot.CollectedAt.ToLocalTime()));
            var after = _metricsHistory.LastSequence ?? Math.Max(0, snapshot.Sequence - 1000);
            var page = await Client.ExecuteAsync((api, address, token, ct) =>
                api.GetAdminMetricsHistoryAsync(address, token, after, 1000, _metricsHistory.Process, ct), _lifetime.Token);
            if (_lifetime.IsCancellationRequested || !CanViewMonitoring)
            {
                _metricsHistory.Clear();
                OnPropertyChanged(nameof(ChartHistory));
                return;
            }

            _metricsHistory.Apply(page);
        }
        else
        {
            UpdateVoiceCapacityDiagnostics(null, null);
            Metrics.Clear();
            SelectedChartMetric = null;
            CpuUsage = MemoryUsage = DiskAvailable = "—";
            _metricsHistory.Clear();
            MonitoringUpdated = TextValue.Resource("UiNoData");
        }

        OnPropertyChanged(nameof(ChartHistory));
        RefreshServerCharts();
        RefreshMetricPage();
        OnPropertyChanged(nameof(CanExportMetrics));
        ExportMetricsCommand.NotifyCanExecuteChanged();
    }

    private void UpdateVoiceCapacityDiagnostics(MetricReadingDto? rooms, MetricReadingDto? peers)
    {
        VoiceRoomsCapacitySummary = VoiceCapacitySummary(rooms, _runtimeDiagnosticsMaximumRooms);
        VoicePeersCapacitySummary = VoiceCapacitySummary(peers, _runtimeDiagnosticsMaximumPeers);
        VoiceRoomsCapacityObservedAt = MetricObservedAt(rooms);
        VoicePeersCapacityObservedAt = MetricObservedAt(peers);
    }

    private TextValue VoiceCapacitySummary(MetricReadingDto? reading, decimal maximum)
    {
        if (reading is not { Availability: "available", Value: { } value } || !double.IsFinite(value) || value < 0)
            return TextValue.Resource("AdminRuntimeMetricUnavailable");

        var active = (int)Math.Round(value, MidpointRounding.AwayFromZero);
        return _runtimeSettingsConfirmedForDiagnostics && maximum > 0
            ? TextValue.Resource("AdminRuntimeCapacityMeasured", active, maximum,
                Math.Max(0, maximum - active))
            : TextValue.Resource("AdminRuntimeCapacityObserved", active);
    }

    private static TextValue MetricObservedAt(MetricReadingDto? reading) => reading?.ObservedAt is { } observedAt
        ? TextValue.Resource("UiUpdatedAt", TextValue.Raw("{0:G}", observedAt.ToLocalTime()))
        : TextValue.Resource("AdminRuntimeMetricUnavailable");

    private async Task RefreshRuntimeSettingsForDiagnosticsAsync()
    {
        var settings = await Client.ExecuteAsync((api, address, token, ct) =>
            api.GetAdminRuntimeSettingsAsync(address, token, ct), _lifetime.Token);
        if (_lifetime.IsCancellationRequested || !CanManageServerSettings) return;
        _runtimeDiagnosticsMaximumRooms = settings.MaximumActiveVoiceRooms;
        _runtimeDiagnosticsMaximumPeers = settings.MaximumActiveVoicePeers;
        _runtimeSettingsConfirmedForDiagnostics = true;
    }

    [RelayCommand(CanExecute = nameof(CanExportMetrics))]
    private Task ExportMetricsAsync()
    {
        return RunAsync(async () =>
        {
            var shown = ChartHistory;
            if (shown.Count == 0 || _metricsHistory.Process is not { } process ||
                _metricsDestinationPicker is not { } picker) return;
            var token = _lifetime.Token;
            var page = await Client.ExecuteAsync((api, address, session, ct) => api.ExportAdminMetricsAsync(address,
                session, Math.Max(0, shown[0].Sequence - 1), 1000, process, ct), token);
            if (token.IsCancellationRequested || !Client.CanOpenSection("diagnostics") ||
                !ReferenceEquals(_metricsDestinationPicker, picker)) return;

            var bounded = page with
            {
                Samples = (ServerMetricsSnapshotDto[])[.. page.Samples.Where(sample => sample.Sequence <= shown[^1].Sequence)]
            };
            await AdministrationMetricsExport.WriteAsync(bounded, picker,
                () => !token.IsCancellationRequested && Client.CanOpenSection("diagnostics") &&
                      ReferenceEquals(_metricsDestinationPicker, picker),
                () => Client.CanOpenSection("diagnostics"), token);
        });
    }

    private async Task LoadFilesAsync(bool preserveLimitsDraft = false)
    {
        var usage = await Client.ExecuteAsync(
            (api, address, token, ct) => api.GetAdminFileSettingsAsync(address, token, ct), _lifetime.Token);
        if (_lifetime.IsCancellationRequested || !Client.CanOpenSection("fileLimits")) return;
        ApplyFileSettings(usage, preserveLimitsDraft);
        await LoadStorageAsync(page: preserveLimitsDraft ? _storagePage : 0);
        if (_lifetime.IsCancellationRequested || !Client.CanOpenSection("fileLimits")) return;
        var uploads =
            await Client.ExecuteAsync((api, address, token, ct) => api.GetAdminFileUploadsAsync(address, token, ct),
                _lifetime.Token);
        if (_lifetime.IsCancellationRequested || !Client.CanOpenSection("fileLimits")) return;
        FileUploads.ReplaceWith(uploads.OrderBy(upload => upload.ExpiresAt).Select(upload =>
            new AdministrationUploadItem(upload, () => RunAsync(async () =>
            {
                await Client.ExecuteAsync(
                    (api, address, token, ct) => api.CancelAdminFileUploadAsync(address, token, upload.UploadId, ct),
                    _lifetime.Token);
                await LoadFilesAsync(true);
                SetFormSaved("AdminFormsUxUploadCanceled");
            }))));
        OnPropertyChanged(nameof(HasUploads));
        OnPropertyChanged(nameof(UploadCount));
        UploadPager.Update(FileUploads.Count);
        OnPropertyChanged(nameof(PagedUploads));
    }

    private void ApplyFileSettings(FileStorageUsageDto usage, bool preserveDraft = false)
    {
        _fileUsage = usage;
        if (!preserveDraft || !HasFileLimitChanges)
        {
            _fileLimits.Apply(usage);
            (MaximumFileMiB, FileQuotaMiB) = _fileLimits.Saved;
        }

        FileUsage = TextValue.Resource("AdminFileUsage", FormatBytes(usage.UsedBytes), FormatBytes(usage.QuotaBytes),
            FormatBytes(usage.ReservedBytes), FormatBytes(usage.AvailableBytes));
        FileDiskUsage = TextValue.Resource("AdminFileDiskUsage", FormatBytes(usage.PreviewBytes));
        foreach (var name in new[]
                 {
                     nameof(QuotaCapacityBytes), nameof(QuotaUsedBytes), nameof(QuotaCommittedBytes),
                     nameof(QuotaSummary), nameof(QuotaPercent), nameof(QuotaReservedValue),
                     nameof(QuotaAvailableValue), nameof(HasQuotaUsage), nameof(ServerDiskUsage)
                 }) OnPropertyChanged(name);
        RefreshFormCommands();
    }

    private async Task SaveFileSettingsCoreAsync()
    {
        var request = _fileLimits.CreateRequest(MaximumFileMiB, FileQuotaMiB);
        var usage = await Client.ExecuteAsync((api, address, token, ct) =>
            api.UpdateAdminFileSettingsAsync(address, token, request, ct), _lifetime.Token);
        ApplyFileSettings(usage);
        SetFormSaved("AdminFormsUxFileLimitsSaved");
    }

    internal static TextValue FormatBytes(double size)
    {
        return size switch
        {
            >= 1073741824 => TextValue.Resource("AdminStorageGiB", TextValue.Number(size / 1073741824, "0.##")),
            >= 1048576 => TextValue.Resource("AdminStorageMiB", TextValue.Number(size / 1048576, "0.##")),
            >= 1024 => TextValue.Resource("AdminStorageKiB", TextValue.Number(size / 1024, "0.##")),
            _ => TextValue.Resource("UiBytes", TextValue.Number(size, "0"))
        };
    }
}
