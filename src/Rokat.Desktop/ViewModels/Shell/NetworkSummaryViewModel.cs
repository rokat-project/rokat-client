using CommunityToolkit.Mvvm.ComponentModel;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Projects the current server's network measurements and layout separators.</summary>
public sealed class NetworkSummaryViewModel : ObservableObject
{
    public NetworkMetricViewModel PingMetric { get; } = new();
    public NetworkMetricViewModel LossMetric { get; } = new();
    public NetworkMetricViewModel UploadMetric { get; } = new();
    public NetworkMetricViewModel DownloadMetric { get; } = new();
    public bool HasTransferMetrics => UploadMetric.HasValue || DownloadMetric.HasValue;
    public bool IsTransferPoor => UploadMetric.IsPoor || DownloadMetric.IsPoor;
    public bool IsTransferFair => !IsTransferPoor && (UploadMetric.IsFair || DownloadMetric.IsFair);
    public bool IsTransferGood => !IsTransferPoor && !IsTransferFair && (UploadMetric.IsGood || DownloadMetric.IsGood);
    public bool ShowPingDivider => PingMetric.HasValue && LossMetric.HasValue;
    public bool ShowTransferDivider => (PingMetric.HasValue || LossMetric.HasValue) && HasTransferMetrics;

    public NetworkSummaryViewModel()
    {
        foreach (var metric in new[] { PingMetric, LossMetric, UploadMetric, DownloadMetric })
            metric.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName is nameof(NetworkMetricViewModel.IsGood) or nameof(NetworkMetricViewModel.IsFair)
                    or nameof(NetworkMetricViewModel.IsPoor))
                {
                    OnPropertyChanged(nameof(IsTransferGood));
                    OnPropertyChanged(nameof(IsTransferFair));
                    OnPropertyChanged(nameof(IsTransferPoor));
                }

                if (args.PropertyName != nameof(NetworkMetricViewModel.HasValue)) return;
                OnPropertyChanged(nameof(HasTransferMetrics));
                OnPropertyChanged(nameof(ShowPingDivider));
                OnPropertyChanged(nameof(ShowTransferDivider));
            };
    }

    internal void Set(double? ping, double? loss, double? upload, double? download,
        int pingQuality, int lossQuality, int quality)
    {
        PingMetric.Set(ping, false, pingQuality);
        LossMetric.Set(loss, false, lossQuality);
        UploadMetric.Set(upload, true, quality);
        DownloadMetric.Set(download, true, quality);
    }
}
