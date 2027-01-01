using Rokat.Media;

namespace Rokat.Desktop.ViewModels.Video;

/// <summary>Supplies the admitted room ceiling to the publication settings when the picker is open.</summary>
public sealed partial class VideoViewModel
{
    public ScreenEncodingViewModel? ScreenEncoding { get; private set; }

    private void RefreshScreenQuality()
    {
        if (!IsPublishPanelOpen) return;
        if (ScreenEncoding is not { } encoding)
        {
            ScreenEncoding = encoding = new ScreenEncodingViewModel();
            encoding.Changed += OnScreenEncodingChanged;
            OnPropertyChanged(nameof(ScreenEncoding));
            _ = LoadScreenEncodersAsync(encoding);
        }

        encoding.UpdateBounds(_media?.QualityPolicy?.MaximumScreenSharePreset ?? ScreenSharePreset.P4K60,
            SelectedNativeSize, _media?.Video?.UseCpuScreenProcessing == true);
    }

    private async Task LoadScreenEncodersAsync(ScreenEncodingViewModel encoding)
    {
        ScreenEncoderCapabilities encoders = default;
        try
        {
            if (_media is { } media) encoders = await media.GetScreenEncoderCapabilitiesAsync();
        }
        catch (Exception error) when (error is IOException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _logger.Debug("Screen encoder detection failed: {ErrorType}", error.GetType().Name);
        }

        if (!_disposed && ReferenceEquals(ScreenEncoding, encoding)) encoding.SetStreamEncoders(encoders);
    }

    private void OnScreenEncodingChanged()
    {
        OnPropertyChanged(nameof(IsSourceProfileAllowed));
        OnPropertyChanged(nameof(SourceChoiceError));
        OnPropertyChanged(nameof(CanStartPublish));
        StartPublishCommand.NotifyCanExecuteChanged();
    }

    private void RetireScreenEncoding()
    {
        if (ScreenEncoding is { } encoding) encoding.Changed -= OnScreenEncodingChanged;
        ScreenEncoding = null;
    }
}
