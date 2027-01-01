using Rokat.Client.Core.Audio;

namespace Rokat.Desktop.ViewModels.Voice;

/// <summary>Routes voice cues to the shared playback adapter without blocking media transitions or the UI thread.</summary>
public sealed partial class VoiceViewModel
{
    private void OnVoiceSoundRequested(AppSound sound)
    {
        if (_disposed || _lifetime.IsCancellationRequested || _eventSounds is null) return;
        if (sound is (AppSound.PttActivate or AppSound.PttDeactivate) && !_audioPreferences.PushToTalkSoundsEnabled)
            return;
        _ = PlayVoiceSoundAsync(sound);
    }

    private async Task PlayVoiceSoundAsync(AppSound sound)
    {
        try
        {
            if (sound is AppSound.ParticipantJoin or AppSound.ParticipantLeave)
                await _eventSounds!.PlayNotificationAsync(sound, _lifetime.Token).ConfigureAwait(false);
            else
                await _eventSounds!.PlayAsync(sound, _lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.Warning("Voice event sound failed. Sound={Sound} ErrorType={ErrorType}", sound,
                exception.GetType().Name);
        }
    }
}
