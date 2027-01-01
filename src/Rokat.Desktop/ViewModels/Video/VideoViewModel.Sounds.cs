using Avalonia.Threading;
using Rokat.Client.Core.Audio;
using Rokat.Client.Core.Media;
using Rokat.Media;

namespace Rokat.Desktop.ViewModels.Video;

/// <summary>Announces confirmed screen publications and viewers without replaying room or reconnect snapshots.</summary>
public sealed partial class VideoViewModel
{
    private readonly Lock _soundSync = new();
    private readonly VideoSoundPolicy _videoSounds = new();

    private void OnMediaSoundStateChanged(GlobalMediaCoordinator media)
    {
        CaptureVideoSounds(media);
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && ReferenceEquals(_media, media)) RefreshPresentation();
        });
    }

    private void RefreshVideoSounds()
    {
        if (_media is { } media) CaptureVideoSounds(media);
    }

    private void WatchScreenForSounds(string? identity)
    {
        lock (_soundSync)
        {
            _videoSounds.WatchScreen(identity);
        }
    }

    private void CaptureVideoSounds(GlobalMediaCoordinator media)
    {
        lock (_soundSync)
        {
            if (_disposed || _eventSounds is null || !ReferenceEquals(_media, media)) return;
            // Observe each confirmed publication before UI posts can collapse a fast start/stop into one frame.
            var target = media.Video?.SelectedVideoTarget is { Source: MediaTrackSource.Screen } screen
                ? screen.ParticipantIdentity
                : null;
            foreach (var cue in _videoSounds.Observe(media.CurrentVoice, media.State, media.VoiceState,
                         media.Video?.IsScreenPublishing == true, media.LocalParticipantIdentity, target))
                _ = PlayVideoSoundAsync(cue.Sound, cue.IsNotification);
        }
    }

    private async Task PlayVideoSoundAsync(AppSound sound, bool notification)
    {
        try
        {
            if (notification) await _eventSounds!.PlayNotificationAsync(sound, _lifetime.Token).ConfigureAwait(false);
            else await _eventSounds!.PlayAsync(sound, _lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            _logger.Debug("Video event sound failed: {Sound}, {ErrorType}", sound, error.GetType().Name);
        }
    }
}
