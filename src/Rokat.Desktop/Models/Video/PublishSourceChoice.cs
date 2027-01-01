using System.ComponentModel;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;
using Rokat.Media;
using Rokat.Media.Capture;

namespace Rokat.Desktop.Models.Video;

/// <summary>Unifies cameras, windows and displays while preserving the publishing adapter and explicit audio choice.</summary>
public sealed partial class PublishSourceChoice(
    CaptureSource captureSource,
    MediaTrackSource source,
    Action? viewportChanged = null) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    public partial CaptureSource CaptureSource { get; private set; } = captureSource;

    public string Id => CaptureSource.Id;
    public string DisplayName => CaptureSource.DisplayName;
    public MediaTrackSource Source { get; } = source;
    public IRelayCommand<PublishSourceChoice>? SelectCommand { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlaceholder))]
    [NotifyPropertyChangedFor(nameof(IsPreviewLoading))]
    public partial Bitmap? Image { get; set; }

    public bool IsPlaceholder => Image is null;
    public bool IsPreviewLoading => IsPlaceholder && !PreviewUnavailable && PreviewVisible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlaceholderText))]
    [NotifyPropertyChangedFor(nameof(IsPreviewLoading))]
    public partial bool PreviewUnavailable { get; set; }

    [ObservableProperty] public partial bool IsSelected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPreviewLoading))]
    public partial bool PreviewVisible { get; set; }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PreviewVisible)) viewportChanged?.Invoke();
        base.OnPropertyChanged(e);
    }

    public TextValue PlaceholderText =>
        TextValue.Resource(PreviewUnavailable ? "UiPreviewUnavailable" : "VideoPreviewPending");

    public TextValue SourceLabel => TextValue.Resource(Source == MediaTrackSource.Camera ? "UiCamera" :
        Id.StartsWith("window:", StringComparison.Ordinal) ? "VideoWindow" : "VideoScreen");

    public void UpdateSource(CaptureSource value)
    {
        if (value.Id != Id)
            throw new ArgumentException("A source choice cannot change native identity.", nameof(value));
        CaptureSource = value;
    }
}
