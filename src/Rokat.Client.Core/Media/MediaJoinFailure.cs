using Rokat.Client.Core.Transport;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Core.Media;

/// <summary>Preserves server errors and describes local failures by the step that actually failed.</summary>
public static class MediaJoinFailure
{
    public static string GetCode(Exception error, MediaJoinStage? stage = null)
    {
        if (error is AppApiException api) return api.ServerCode ?? api.Code.ToString();
        return stage switch
        {
            MediaJoinStage.Transport when error is TimeoutException => "MediaConnectionTimeout",
            MediaJoinStage.Transport => "MediaConnectionFailed",
            MediaJoinStage.AudioDevices => "AudioDeviceUnavailable",
            MediaJoinStage.AudioOutput => "AudioOutputUnavailable",
            MediaJoinStage.Microphone => "MicrophonePublishFailed",
            MediaJoinStage.Audio => "AudioStartFailed",
            MediaJoinStage.Video => "VideoStartFailed",
            _ => "Unavailable"
        };
    }
}
