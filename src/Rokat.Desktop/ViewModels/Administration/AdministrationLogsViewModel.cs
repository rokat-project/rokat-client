using Rokat.Desktop.Infrastructure.Shell;
using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Administration;
using Rokat.Desktop.Diagnostics;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;
using Rokat.Media.Diagnostics;
using Serilog;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Owns opt-in server log polling and the bounded log view for one administration context.</summary>
public sealed partial class AdministrationLogsViewModel : ObservableObject, IDisposable
{
    private enum LogListState { NotLoaded, Ready, Cleared, Failed }

    private readonly AdministrationClient _client;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifetime;
    private readonly CancellationToken _token;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private CancellationTokenSource? _readOperation;
    private bool _visible, _reading, _disposed;
    private CancellationTokenSource? _archiveOperation;
    private Func<CancellationToken, Func<PickedLocalFile, CancellationToken, Task<bool>>, Task<bool?>>? _archiveDestinationPicker;
    private long _sequence;
    private Guid? _streamId;
    private LogListState _listState;

    public AdministrationLogsViewModel(AdministrationClient client, ILogger logger, CancellationToken workspaceToken)
    {
        _client = client;
        _logger = logger;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(workspaceToken);
        _token = _lifetime.Token;
        _timer.Tick += OnTimerTick;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyLogs))]
    [NotifyCanExecuteChangedFor(nameof(ToggleServerLogsCommand))]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LogsToggleLabel))]
    [NotifyCanExecuteChangedFor(nameof(ToggleServerLogsCommand))]
    public partial bool IsLogStreaming { get; private set; }

    [ObservableProperty]
    public partial TextValue LogsStatus { get; private set; } = TextValue.Resource("AdminLogsIdle");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ArchiveStatusIsError))]
    public partial TextValue? ArchiveStatus { get; private set; }

    public bool ArchiveStatusIsError => ArchiveStatus?.ResourceKey is "AdminDiagnosticsArchiveFailed"
        or "AdminDiagnosticsArchivePartial";

    [RelayCommand]
    private void DismissArchiveStatus() => ArchiveStatus = null;

    public ObservableCollection<AdministrationLogItem> ServerLogs { get; } = [];
    public bool HasServerLogs => ServerLogs.Count > 0;
    public bool ShowEmptyLogs => !HasServerLogs && !IsBusy && _listState != LogListState.Failed;
    public TextValue EmptyLogsHint => TextValue.Resource(_listState switch
    {
        LogListState.Cleared => "AdminLogsLocalCleared",
        LogListState.Ready => "AdminLogsNoEntries",
        _ => "AdminLogsEmpty"
    });
    public TextValue LogsToggleLabel => TextValue.Resource(IsLogStreaming ? "AdminLogsStop" : "AdminLogsStart");
    public bool CanToggleLogs => !_disposed && _visible && (IsLogStreaming || !IsBusy) &&
                                 _client.CanOpenSection("diagnostics");
    public bool CanExportArchive => !_disposed && _archiveOperation is null && _client.CanOpenSection("diagnostics");
    private bool CanStartArchiveExport => CanExportArchive && _archiveDestinationPicker is not null;
    public bool IsExportingArchive => _archiveOperation is not null;

    internal void SetArchiveDestinationPicker(
        Func<CancellationToken, Func<PickedLocalFile, CancellationToken, Task<bool>>, Task<bool?>> picker)
    {
        if (_disposed || ReferenceEquals(_archiveDestinationPicker, picker)) return;
        _archiveDestinationPicker = picker;
        ExportArchiveCommand.NotifyCanExecuteChanged();
    }

    internal void ClearArchiveDestinationPicker(
        Func<CancellationToken, Func<PickedLocalFile, CancellationToken, Task<bool>>, Task<bool?>> picker)
    {
        if (!ReferenceEquals(_archiveDestinationPicker, picker)) return;
        _archiveDestinationPicker = null;
        ExportArchiveCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanStartArchiveExport))]
    private async Task ExportArchiveAsync()
    {
        if (!CanExportArchive || _archiveDestinationPicker is not { } picker) return;
        var token = BeginArchiveExport();
        var archiveAccepted = false;
        try
        {
            var partial = await picker(token, (destination, pickerToken) =>
            {
                pickerToken.ThrowIfCancellationRequested();
                if (!IsCurrentArchiveExport(token) || !_client.CanOpenSection("diagnostics") ||
                    !ReferenceEquals(_archiveDestinationPicker, picker))
                    throw new OperationCanceledException(pickerToken);
                archiveAccepted = true;
                return LocalDiagnosticArchiveSave.SaveAsync(destination.Path, WriteDiagnosticArchiveAsync, token,
                    destination.OverwriteConfirmed);
            });
            if (token.IsCancellationRequested || !_client.CanOpenSection("diagnostics")) partial = null;
            CompleteArchiveExport(partial, false, token);
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested ||
                                                       error.CancellationToken.IsCancellationRequested ||
                                                       !IsCurrentArchiveExport(token) ||
                                                       !_client.CanOpenSection("diagnostics") ||
                                                       !ReferenceEquals(_archiveDestinationPicker, picker))
        {
            CompleteArchiveExport(null, false, token);
        }
        catch (Exception error)
        {
            var failed = IsCurrentArchiveExport(token) && !token.IsCancellationRequested &&
                         _client.CanOpenSection("diagnostics") &&
                         (archiveAccepted || ReferenceEquals(_archiveDestinationPicker, picker));
            if (failed)
                _logger.WriteSafeFailure(error, "SaveServerDiagnosticArchive");
            CompleteArchiveExport(null, failed, token);
        }
    }

    private bool IsCurrentArchiveExport(CancellationToken token)
    {
        return !_disposed && _archiveOperation is { } operation && operation.Token == token;
    }

    private void CompleteArchiveExport(bool? partial, bool failed, CancellationToken token)
    {
        if (IsCurrentArchiveExport(token)) CompleteArchiveExport(partial, failed);
    }

    public CancellationToken BeginArchiveExport()
    {
        _archiveOperation = CancellationTokenSource.CreateLinkedTokenSource(_token);
        ArchiveStatus = TextValue.Resource("AdminDiagnosticsArchiveWorking");
        OnPropertyChanged(nameof(CanExportArchive));
        OnPropertyChanged(nameof(IsExportingArchive));
        ExportArchiveCommand.NotifyCanExecuteChanged();
        return _archiveOperation.Token;
    }

    public void CompleteArchiveExport(bool? partial, bool failed = false)
    {
        _archiveOperation?.Dispose();
        _archiveOperation = null;
        if (_disposed) return;
        ArchiveStatus = failed ? TextValue.Resource("AdminDiagnosticsArchiveFailed") : partial is { } hasPartial
            ? TextValue.Resource(hasPartial ? "AdminDiagnosticsArchivePartial" : "AdminDiagnosticsArchiveDone")
            : null;
        OnPropertyChanged(nameof(CanExportArchive));
        OnPropertyChanged(nameof(IsExportingArchive));
        ExportArchiveCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Writes a bounded server diagnostics archive using only explicitly allowlisted fields.</summary>
    public async Task<bool> WriteDiagnosticArchiveAsync(Stream destination, CancellationToken cancellationToken)
    {
        var partial = false;
        var failedSections = new List<string>();
        var logItems = Array.Empty<SafeServerLog>();
        try
        {
            var logs = await _client.ExecuteAsync((api, address, token, ct) =>
                api.GetAdminLogsAsync(address, token, 0, null, ct), cancellationToken);
            logItems = [.. logs.Items.Select(ToSafeServerLog)];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            partial = true;
            failedSections.Add("serverLogs");
            _logger.WriteSafeFailure(error, "ExportServerDiagnostics", stage: "ServerLogs");
        }

        const int historyLimit = 1000;
        ServerMetricsSnapshotDto? currentSnapshot = null;
        bool? collectionEnabled = null;
        var history = new List<SafeMetricSnapshot>();
        try
        {
            var current = await _client.ExecuteAsync((api, address, token, ct) =>
                api.GetAdminMetricsAsync(address, token, ct), cancellationToken);
            collectionEnabled = current.CollectionEnabled;
            currentSnapshot = current.Snapshot;
            if (currentSnapshot is { } snapshot)
            {
                var after = Math.Max(0, snapshot.Sequence - historyLimit);
                var processId = snapshot.ProcessInstanceId;
                while (after < snapshot.Sequence && history.Count < historyLimit)
                {
                    var page = await _client.ExecuteAsync((api, address, token, ct) =>
                        api.ExportAdminMetricsAsync(address, token, after, Math.Min(250, historyLimit - history.Count),
                            processId, ct), cancellationToken);
                    if (page.ProcessInstanceId != processId || (page.ResetRequired && history.Count > 0))
                    {
                        partial = true;
                        failedSections.Add("metricsHistoryChanged");
                        break;
                    }
                    history.AddRange(page.Samples.Where(sample => sample.ProcessInstanceId == processId &&
                                                                  sample.Sequence > after &&
                                                                  sample.Sequence <= snapshot.Sequence)
                        .Select(ToSafeMetricSnapshot));
                    if (!page.HasMore || page.NextSequence <= after) break;
                    after = page.NextSequence;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error)
        {
            partial = true;
            failedSections.Add("serverMetrics");
            _logger.WriteSafeFailure(error, "ExportServerDiagnostics", stage: "ServerMetrics");
        }

        await Task.Run(() => WriteArchiveAsync(destination, logItems, currentSnapshot, history, collectionEnabled,
            failedSections, partial, historyLimit, cancellationToken), cancellationToken);
        return partial;
    }

    private static async Task WriteArchiveAsync(Stream destination, SafeServerLog[] logItems,
        ServerMetricsSnapshotDto? currentSnapshot, List<SafeMetricSnapshot> history, bool? collectionEnabled,
        List<string> failedSections, bool partial, int historyLimit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var archive = new ZipArchive(destination, ZipArchiveMode.Create, true);
        await WriteJsonEntryAsync(archive, "manifest.json", writer =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("formatVersion", 1);
            writer.WriteNumber("maximumHistorySamples", historyLimit);
            writer.WriteString("createdAtUtc", DateTimeOffset.UtcNow);
            writer.WriteBoolean("partial", partial);
            writer.WriteStartArray("unavailableSections");
            foreach (var section in failedSections) writer.WriteStringValue(section);
            writer.WriteEndArray();
            writer.WriteStartArray("contents");
            writer.WriteStringValue("server-logs.json");
            writer.WriteStringValue("server-metrics.json");
            writer.WriteEndArray();
            writer.WriteEndObject();
        }, cancellationToken);
        await WriteJsonEntryAsync(archive, "server-logs.json", writer =>
        {
            writer.WriteStartObject();
            writer.WriteBoolean("messageTextIncluded", false);
            writer.WriteStartArray("entries");
            foreach (var entry in logItems)
            {
                writer.WriteStartObject();
                writer.WriteNumber("sequence", entry.Sequence);
                writer.WriteString("timestampUtc", entry.TimestampUtc);
                writer.WriteString("level", entry.Level);
                if (entry.RequestId is { } requestId) writer.WriteString("requestId", requestId);
                if (entry.Operation is { } operation) writer.WriteString("operation", operation);
                if (entry.FailureCode is { } failureCode) writer.WriteString("failureCode", failureCode);
                if (entry.ErrorType is { } errorType) writer.WriteString("errorType", errorType);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }, cancellationToken);
        await WriteJsonEntryAsync(archive, "server-metrics.json", writer =>
        {
            writer.WriteStartObject();
            if (collectionEnabled is { } enabled) writer.WriteBoolean("collectionEnabled", enabled);
            else writer.WriteNull("collectionEnabled");
            if (currentSnapshot is not null)
            {
                writer.WriteStartObject("current");
                WriteSafeMetricSnapshot(writer, ToSafeMetricSnapshot(currentSnapshot));
                writer.WriteEndObject();
            }
            else writer.WriteNull("current");
            writer.WriteStartArray("history");
            foreach (var sample in history)
            {
                writer.WriteStartObject();
                WriteSafeMetricSnapshot(writer, sample);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }, cancellationToken);
    }

    private static readonly HashSet<string> SafeMetricNames =
    [
        with(StringComparer.Ordinal),
        "process.cpu_percent", "process.cpu_cores", "process.working_set_bytes", "process.private_memory_bytes",
        "process.cpu_seconds_total", "process.uptime_seconds", "process.network.sent_bytes",
        "process.network.received_bytes", "database.file_bytes", "database.wal_bytes", "database.shm_bytes",
        "database.readable", "storage.available_bytes", "signalr.connections", "signalr.profiles",
        "http.requests.completed", "http.responses.client_errors", "http.responses.server_errors",
        "http.requests.aborted", "http.duration.mean_ms", "signalr.commands.completed",
        "signalr.commands.failed", "signalr.commands.aborted",
        "chat.messages.created", "chat.messages.per_second", "outbox.events.pending",
        "outbox.events.oldest_age_seconds", "outbox.events.retry_attempts", "chat.confirmation.p50_ms",
        "chat.confirmation.p95_ms", "chat.delivery.p50_ms", "chat.delivery.p95_ms", "diagnostics.collection.duration_ms",
        "sfu.rooms", "sfu.participants", "sfu.publications", "sfu.publications.microphone",
        "sfu.publications.camera", "sfu.publications.screen", "sfu.publications.screen_audio",
        "sfu.publications.unknown", "sfu.inventory.complete", "sfu.inventory.duration_ms",
        "sfu.inventory.requests", "sfu.inventory.attempts_total", "sfu.inventory.failures_total",
        "sfu.inventory.failure_percent", "sfu.inventory.age_seconds", "sfu.cpu_percent",
        "sfu.cpu_cores", "sfu.cpu_seconds_total", "sfu.process_started_unix_seconds",
        "sfu.memory_bytes", "sfu.metrics.success", "sfu.metrics.duration_ms"
    ];

    private static readonly HashSet<string> SafeLogLevels =
        [with(StringComparer.Ordinal), "Verbose", "Debug", "Information", "Warning", "Error", "Fatal"];

    private static string SafeLogLevel(string value) => SafeLogLevels.Contains(value) ? value : "Unknown";

    private static SafeServerLog ToSafeServerLog(AdminLogEntryDto entry)
    {
        var diagnostic = entry.Diagnostic;
        return new SafeServerLog(entry.Sequence, entry.Timestamp.ToUniversalTime(), SafeLogLevel(entry.Level),
            DiagnosticRequestId.Normalize(diagnostic?.RequestId),
            SafeSymbol(diagnostic?.Operation, 128), SafeSymbol(diagnostic?.FailureCode, 128),
            SafeSymbol(diagnostic?.ErrorType, 256));
    }

    private static string? SafeSymbol(string? value, int limit) => value is { Length: > 0 } &&
        value.Length <= limit && value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or '+' or '`') ? value : null;

    private static SafeMetricSnapshot ToSafeMetricSnapshot(ServerMetricsSnapshotDto snapshot)
    {
        return new SafeMetricSnapshot(snapshot.Sequence, snapshot.CollectedAt.ToUniversalTime(),
            double.IsFinite(snapshot.WindowSeconds) ? snapshot.WindowSeconds : null,
            (SafeMetric[])[.. snapshot.Metrics.Where(metric => SafeMetricNames.Contains(metric.Name))
                .Select(metric => new SafeMetric(metric.Name,
                    metric.Value is { } value && double.IsFinite(value) ? value : null,
                    metric.Availability is "available" or "notAvailable" or "failed" or "warmingUp"
                        ? metric.Availability
                        : "unknown"))]);
    }

    private static void WriteSafeMetricSnapshot(Utf8JsonWriter writer, SafeMetricSnapshot snapshot)
    {
        writer.WriteNumber("sequence", snapshot.Sequence);
        writer.WriteString("collectedAtUtc", snapshot.CollectedAtUtc);
        if (snapshot.WindowSeconds is { } window) writer.WriteNumber("windowSeconds", window);
        else writer.WriteNull("windowSeconds");
        writer.WriteStartArray("metrics");
        foreach (var metric in snapshot.Metrics)
        {
            writer.WriteStartObject();
            writer.WriteString("name", metric.Name);
            if (metric.Value is { } value) writer.WriteNumber("value", value);
            else writer.WriteNull("value");
            writer.WriteString("status", metric.Status);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    private static async Task WriteJsonEntryAsync(ZipArchive archive, string name, Action<Utf8JsonWriter> write,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = archive.CreateEntry(name, CompressionLevel.Fastest);
        await using var stream = await entry.OpenAsync(cancellationToken);
        await using var writer = new Utf8JsonWriter(stream);
        write(writer);
        await writer.FlushAsync(cancellationToken);
    }

    private sealed record SafeServerLog(long Sequence, DateTimeOffset TimestampUtc, string Level, string? RequestId,
        string? Operation, string? FailureCode, string? ErrorType);
    private sealed record SafeMetricSnapshot(long Sequence, DateTimeOffset CollectedAtUtc, double? WindowSeconds,
        IReadOnlyList<SafeMetric> Metrics);
    private sealed record SafeMetric(string Name, double? Value, string Status);

    public void SetVisible(bool visible)
    {
        _visible = visible;
        if (!visible && IsLogStreaming) Stop();
        OnPropertyChanged(nameof(CanToggleLogs));
        ToggleServerLogsCommand.NotifyCanExecuteChanged();
    }

    public void RefreshAccess()
    {
        if (!_client.CanOpenSection("diagnostics"))
        {
            _archiveOperation?.Cancel();
            Stop();
            ServerLogs.Clear();
            _sequence = 0;
            _streamId = null;
            SetLogListState(LogListState.NotLoaded);
        }

        OnPropertyChanged(nameof(CanToggleLogs));
        OnPropertyChanged(nameof(CanExportArchive));
        ToggleServerLogsCommand.NotifyCanExecuteChanged();
        ExportArchiveCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanToggleLogs), AllowConcurrentExecutions = true)]
    private async Task ToggleServerLogsAsync()
    {
        if (!CanToggleLogs) return;
        if (IsLogStreaming)
        {
            Stop();
            return;
        }

        IsLogStreaming = true;
        await ReadAsync();
        if (_visible && IsLogStreaming) _timer.Start();
    }

    [RelayCommand]
    private void ClearServerLogs()
    {
        ServerLogs.Clear();
        SetLogListState(LogListState.Cleared);
    }

    private void SetLogListState(LogListState state)
    {
        _listState = state;
        OnPropertyChanged(nameof(HasServerLogs));
        OnPropertyChanged(nameof(ShowEmptyLogs));
        OnPropertyChanged(nameof(EmptyLogsHint));
    }

    private void Stop()
    {
        _timer.Stop();
        _readOperation?.Cancel();
        IsLogStreaming = false;
        LogsStatus = TextValue.Resource("AdminLogsStopped");
    }

    private void OnTimerTick(object? sender, EventArgs _) =>
        UiEvent.Observe(ReadAsync());

    private async Task ReadAsync()
    {
        if (_disposed || _reading || !_visible || !IsLogStreaming ||
            !_client.CanOpenSection("diagnostics")) return;
        _reading = true;
        IsBusy = true;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(_token);
        _readOperation = operation;
        try
        {
            var page = await _client.ExecuteAsync((api, address, token, ct) =>
                api.GetAdminLogsAsync(address, token, _sequence, _streamId, ct), operation.Token);
            if (_disposed || !_visible || !IsLogStreaming || !_client.CanOpenSection("diagnostics")) return;
            if (page.ResetRequired || (_streamId is { } previous && previous != page.StreamId)) ServerLogs.Clear();
            _streamId = page.StreamId;
            _sequence = page.LastSequence;
            foreach (var entry in page.Items) ServerLogs.Add(new AdministrationLogItem(entry));
            while (ServerLogs.Count > 300) ServerLogs.RemoveAt(0);
            LogsStatus = TextValue.Resource("AdminLogsLive", TextValue.Raw("{0:T}", DateTimeOffset.Now));
            SetLogListState(_listState == LogListState.Cleared && !HasServerLogs
                ? LogListState.Cleared
                : LogListState.Ready);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (_disposed || _token.IsCancellationRequested) return;
            _logger.Warning("Live server logs failed with {ErrorType}", exception.GetType().Name);
            Stop();
            LogsStatus = TextValue.Resource("AdminLogsFailed");
            SetLogListState(LogListState.Failed);
        }
        finally
        {
            if (ReferenceEquals(_readOperation, operation)) _readOperation = null;
            IsBusy = false;
            _reading = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_archiveDestinationPicker is { } picker) ClearArchiveDestinationPicker(picker);
        Stop();
        _timer.Tick -= OnTimerTick;
        _archiveOperation?.Cancel();
        _archiveOperation?.Dispose();
        _archiveOperation = null;
        _lifetime.Cancel();
        _lifetime.Dispose();
        ServerLogs.Clear();
    }
}
