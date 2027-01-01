using Rokat.Client.Core.Audio;
using Rokat.Media.Audio;

namespace Rokat.Desktop.Services.Audio;

/// <summary>Plays a test sound on the selected output device and releases the temporary playback mixer.</summary>
internal static class DesktopAudioPreview
{
    public static Task PlayOutputAsync(string? outputId, float gain, CancellationToken token)
    {
        return Task.Run(async () =>
        {
            await using var output = new MiniAudioPlaybackMixer();
            output.SetOutputGain(gain);
            await output.StartAsync(outputId is null or "default" ? null : outputId, token).ConfigureAwait(false);
            await new MixerEventSoundPlayer(output).PlayAsync(AppSound.Message, token).ConfigureAwait(false);
        }, token);
    }
}
