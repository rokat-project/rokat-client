using Rokat.Client.Core.Diagnostics;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Samples the selected server's application and media traffic and clears unavailable or stale status values.</summary>
public sealed partial class MainWindowViewModel
{
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    public partial NetworkSummaryViewModel? NetworkSummary { get; private set; }

    private Task? _networkTelemetryTask;

    public void StartNetworkTelemetry(NetworkTrafficMeter traffic)
    {
        if (_networkTelemetryTask is not null) return;
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ActiveContext)) NetworkSummary = null;
        };
        var telemetry = new NetworkTelemetry(traffic, () => ActiveContext, () => Voice, _logger, ApplyNetworkReading);
        _networkTelemetryTask = telemetry.RunAsync(_lifetime.Token);
    }

    private void ApplyNetworkReading(NetworkReading? reading)
    {
        if (reading is not { } sample)
        {
            NetworkSummary = null;
            return;
        }

        var (ping, loss, upload, download) = sample;
        var pingQuality = ping is null ? 0 : ping <= 150 ? 1 : ping <= 300 ? 2 : 3;
        var lossQuality = loss is null ? 0 : loss < 1 ? 1 : loss < 5 ? 2 : 3;
        var quality = Math.Max(pingQuality, lossQuality);
        var summary = NetworkSummary ?? new NetworkSummaryViewModel();
        summary.Set(ping, loss, upload, download, pingQuality, lossQuality, quality);
        NetworkSummary = summary;
    }
}
