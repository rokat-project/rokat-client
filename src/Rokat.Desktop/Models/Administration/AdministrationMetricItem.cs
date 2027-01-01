using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Formats a diagnostic reading while preserving missing or failed source states.</summary>
public sealed class AdministrationMetricItem(MetricReadingDto metric) : ObservableObject
{
    private MetricReadingDto _metric = metric;
    public string Name => _metric.Name;

    /// <summary>Updates the reading while retaining the metric's UI identity.</summary>
    internal void Update(MetricReadingDto reading)
    {
        if (reading.Name != Name) throw new ArgumentException("Metric name changed.", nameof(reading));
        if (_metric == reading) return;
        _metric = reading;
        OnPropertyChanged(nameof(IsAvailable));
        OnPropertyChanged(nameof(IsFailed));
        OnPropertyChanged(nameof(Source));
        OnPropertyChanged(nameof(Unit));
        OnPropertyChanged(nameof(Value));
        OnPropertyChanged(nameof(ObservedAt));
        OnPropertyChanged(nameof(State));
    }

    public TextValue Label => Name switch
    {
        "process.cpu_percent" => TextValue.Resource("UiProcessor"),
        "process.working_set_bytes" => TextValue.Resource("UiMemory"),
        "storage.available_bytes" => TextValue.Resource("AdminFreeDisk"),
        "process.private_memory_bytes" => TextValue.Resource("AdminMetricPrivateMemory"),
        "process.cpu_cores" => TextValue.Resource("AdminMetricCores"),
        "process.cpu_seconds_total" => TextValue.Resource("AdminMetricCpuTime"),
        "process.uptime_seconds" => TextValue.Resource("AdminMetricUptime"),
        "process.network.sent_bytes" => TextValue.Resource("AdminMetricSent"),
        "process.network.received_bytes" => TextValue.Resource("AdminMetricReceived"),
        "container.cpu_cores" => TextValue.Resource("AdminMetricContainerCores"),
        "container.cpu_quota_cores" => TextValue.Resource("AdminMetricContainerCpuQuota"),
        "container.cpu_seconds_total" => TextValue.Resource("AdminMetricContainerCpuTime"),
        "container.cpu_throttled_periods_total" => TextValue.Resource("AdminMetricContainerThrottledPeriods"),
        "container.cpu_throttled_seconds_total" => TextValue.Resource("AdminMetricContainerThrottledTime"),
        "container.memory_bytes" => TextValue.Resource("AdminMetricContainerMemory"),
        "container.memory_limit_bytes" => TextValue.Resource("AdminMetricContainerMemoryLimit"),
        "container.network.received_bytes" => TextValue.Resource("AdminMetricContainerReceived"),
        "container.network.sent_bytes" => TextValue.Resource("AdminMetricContainerSent"),
        "http.duration.mean_ms" => TextValue.Resource("AdminMetricHttpDuration"),
        "http.requests.aborted" => TextValue.Resource("AdminMetricHttpAborted"),
        "http.requests.completed" => TextValue.Resource("AdminMetricHttpCompleted"),
        "http.responses.client_errors" => TextValue.Resource("AdminMetricHttpClientErrors"),
        "http.responses.server_errors" => TextValue.Resource("AdminMetricHttpServerErrors"),
        "chat.messages.created" => TextValue.Resource("AdminMetricChatCreated"),
        "chat.messages.per_second" => TextValue.Resource("AdminMetricChatRate"),
        "database.file_bytes" => TextValue.Resource("AdminMetricDatabaseSize"),
        "database.wal_bytes" => TextValue.Resource("AdminMetricDatabaseWal"),
        "database.shm_bytes" => TextValue.Resource("AdminMetricDatabaseShm"),
        "database.readable" => TextValue.Resource("AdminMetricDatabaseRead"),
        "sfu.cpu_percent" => TextValue.Resource("AdminMetricSfuCpu"),
        "sfu.cpu_cores" => TextValue.Resource("AdminMetricSfuCores"),
        "sfu.cpu_seconds_total" => TextValue.Resource("AdminMetricSfuCpuTime"),
        "sfu.memory_bytes" => TextValue.Resource("AdminMetricSfuMemory"),
        "sfu.process_started_unix_seconds" => TextValue.Resource("AdminMetricSfuStarted"),
        "sfu.participants" => TextValue.Resource("AdminMetricSfuParticipants"),
        "sfu.rooms" => TextValue.Resource("UiVoiceRooms"),
        "sfu.publications" => TextValue.Resource("AdminMetricSfuStreams"),
        "sfu.inventory.complete" => TextValue.Resource("AdminMetricSfuComplete"),
        "sfu.inventory.duration_ms" => TextValue.Resource("AdminMetricSfuDuration"),
        "sfu.inventory.requests" => TextValue.Resource("AdminMetricSfuRequests"),
        "sfu.inventory.attempts_total" => TextValue.Resource("AdminMetricSfuAttempts"),
        "sfu.inventory.failures_total" => TextValue.Resource("AdminMetricSfuFailures"),
        "sfu.inventory.failure_percent" => TextValue.Resource("AdminMetricSfuFailureRate"),
        "sfu.inventory.age_seconds" => TextValue.Resource("AdminMetricSfuAge"),
        "chat.confirmation.p50_ms" => TextValue.Resource("AdminMetricConfirmationP50"),
        "chat.confirmation.p95_ms" => TextValue.Resource("AdminMetricConfirmationP95"),
        "chat.delivery.p50_ms" => TextValue.Resource("AdminMetricDeliveryP50"),
        "chat.delivery.p95_ms" => TextValue.Resource("AdminMetricDeliveryP95"),
        _ => TextValue.Raw(Name)
    };

    public bool IsAvailable => _metric.Availability == "available";
    public bool IsFailed => _metric.Availability == "failed";
    public bool ShowCpuHint => Name is "process.cpu_percent" or "sfu.cpu_percent";
    public string Source => _metric.Source;
    public string Unit => _metric.Unit;
    public TextValue Value => Format(_metric);

    public TextValue ObservedAt => _metric.ObservedAt is { } date
        ? TextValue.Raw("{0:G}", date.ToLocalTime())
        : TextValue.Resource("UiNoData");

    public TextValue State => TextValue.Resource(_metric.Availability switch
    {
        "available" => "AdminMetricAvailable",
        "failed" => "AdminMetricFailed",
        "warmingUp" => "AdminMetricWarmingUp",
        _ => "AdminMetricUnavailable"
    });

    public static TextValue Format(MetricReadingDto? reading)
    {
        if (reading is not { Availability: "available", Value: { } value } || !double.IsFinite(value)) return "—";
        return reading.Unit switch
        {
            "bytes" => ViewModels.Administration.AdministrationViewModel.FormatBytes(value),
            "percent" => TextValue.Raw("{0:0.##}%", value),
            "seconds" => TextValue.Resource("UiSeconds", TextValue.Number(value, "0.##")),
            "milliseconds" => TextValue.Resource("UiMilliseconds", TextValue.Number(value, "0.##")),
            "cores" => TextValue.Resource("AdminMetricUnitCores", TextValue.Number(value, "0.##")),
            "messages/s" => TextValue.Resource("AdminMetricUnitMessageRate", TextValue.Number(value, "0.##")),
            "count" or "messages" => TextValue.Number(value, "0.##"),
            "boolean" => TextValue.Resource(value == 0 ? "AdminMetricValueNo" : "AdminMetricValueYes"),
            _ => TextValue.Raw("{0:0.##} {1}", value, reading.Unit)
        };
    }
}
