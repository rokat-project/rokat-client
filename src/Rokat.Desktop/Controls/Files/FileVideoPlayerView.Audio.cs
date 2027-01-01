using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Rokat.Desktop.Services.Files;

namespace Rokat.Desktop.Controls.Files;

/// <summary>Arranges the shared playback controls as a compact audio card with file details and a seek bar.</summary>
public sealed partial class FileVideoPlayerView
{
    internal const double CompactAudioHeight = 80;
    internal const double CompactAudioWidth = 360;
    private (bool Audio, bool Voice, bool Cover)? _audioLayout;
    public event EventHandler<RoutedEventArgs>? DownloadRequested;

    private void ApplyMediaLayout()
    {
        var cover = IsAudio && !IsVoiceMessage && _audioPreview?.Cover is not null;
        if (_audioLayout == (IsAudio, IsVoiceMessage, cover)) return;
        _audioLayout = (IsAudio, IsVoiceMessage, cover);
        MinHeight = PlayerBorder.MinHeight = IsAudio ? CompactAudioHeight : 180;
        VideoCanvas.IsVisible = !IsAudio;
        StopButton.IsVisible = FullscreenButton.IsVisible = !IsAudio;
        AudioNamePanel.IsVisible = AudioDownloadButton.IsVisible = IsAudio;
        AudioCoverFrame.IsVisible = cover;
        PlayButton.Classes.Set("fileAudioStart", IsAudio && !cover);
        PlayButton.Classes.Set("fileAudioCoverStart", cover);
        PlayIcon.Size = IsAudio ? 20 : 16;
        MuteButton.Height = IsAudio ? 18 : 24;
        TimeText.Margin = IsAudio ? default : new Thickness(4, 0);
        TransportPanel.Margin = IsAudio ? default : new Thickness(4);
        TransportPanel.Padding = IsAudio ? IsVoiceMessage ? new Thickness(12) : new Thickness(12, 3) :
            new Thickness(6, 0, 6, 2);
        TransportLayout.RowDefinitions = RowDefinitions.Parse(IsAudio ? "Auto,18,Auto" : "18,24");
        TransportLayout.ColumnDefinitions =
            ColumnDefinitions.Parse(IsAudio ? IsVoiceMessage ? "40,*,40,24,52" :
                cover ? "56,*,24,52" : "40,*,24,52" : "24,24,*,24,Auto,24");
        TransportLayout.ColumnSpacing = IsAudio ? 6 : 2;
        Place(PlayButton, IsAudio ? 0 : 1, 0, IsAudio ? 3 : 1);
        Place(SeekSlider, IsAudio ? 1 : 0, IsAudio ? 1 : 0, columnSpan: IsAudio ? IsVoiceMessage ? 4 : 3 : 6);
        Place(TimeText, IsAudio ? 2 : 1, IsAudio ? 1 : 2);
        Place(MuteButton, IsAudio ? 2 : 1, IsAudio ? IsVoiceMessage ? 3 : 2 : 3);
        Place(VolumeSlider, IsAudio ? 2 : 1, IsAudio ? IsVoiceMessage ? 4 : 3 : 4);
        Place(FullscreenButton, 1, IsAudio ? 3 : 5);
        Place(AudioNamePanel, 0, 1, columnSpan: IsVoiceMessage ? 3 : 2);
        Place(AudioDownloadButton, 0, IsVoiceMessage ? 4 : 3);
        Place(PlaybackRateButton, 2, 2);
        PlaybackRateButton.IsVisible = IsAudio && IsVoiceMessage;
        PlayButton.VerticalAlignment = VerticalAlignment.Center;
        PlayButton.HorizontalAlignment = HorizontalAlignment.Center;
    }

    private void ShowAudioPreview(AudioPreview? preview)
    {
        _audioPreview = preview;
        AudioCoverImage.Source = preview?.Cover;
        UpdateLabels(true);
    }

    private void UpdateAudioName()
    {
        var preview = IsAudio && !IsVoiceMessage && IsAccessAllowed ? _audioPreview : null;
        AudioNameText.Text = string.IsNullOrWhiteSpace(preview?.Title) ? FileName : preview.Title;
        AudioArtistText.Text = preview?.Artist;
        AudioArtistText.IsVisible = !string.IsNullOrWhiteSpace(preview?.Artist);
        ToolTip.SetTip(AudioNamePanel, FileName);
        ToolTip.SetTip(AudioNameText, FileName);
    }

    private void UpdateAudioPreview()
    {
        _audioLoader.Update(_attached && _inViewport && IsEffectivelyVisible && IsAudio && !IsVoiceMessage &&
            IsAccessAllowed && OpenSource is not null ? ReadAudio : null);
    }

    private static void Place(Control control, int row, int column, int rowSpan = 1, int columnSpan = 1)
    {
        Grid.SetRow(control, row);
        Grid.SetColumn(control, column);
        Grid.SetRowSpan(control, rowSpan);
        Grid.SetColumnSpan(control, columnSpan);
    }

    private void OnAudioDownloadClick(object? _, RoutedEventArgs args)
    {
        if (IsAudio && IsAccessAllowed) DownloadRequested?.Invoke(this, args);
    }
}
