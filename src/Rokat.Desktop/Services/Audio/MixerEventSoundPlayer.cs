using System.Collections.Concurrent;
using Rokat.Client.Core.Audio;
using Rokat.Media.Audio;

namespace Rokat.Desktop.Services.Audio;

/// <summary>Caches the recorded event set and plays finite clips without scheduling PCM on the UI thread.</summary>
public sealed class MixerEventSoundPlayer(MiniAudioPlaybackMixer mixer) : IEventSoundPlayer
{
    private readonly ConcurrentDictionary<AppSound, Lazy<Task<float[]>>> _samples = new();

    public Task PlayAsync(AppSound sound, CancellationToken cancellationToken = default)
    {
        return PlayCoreAsync(sound, true, cancellationToken);
    }

    public Task PlayNotificationAsync(AppSound sound, CancellationToken cancellationToken = default)
    {
        return PlayCoreAsync(sound, false, cancellationToken);
    }

    public Task FinishDecodingAsync()
    {
        return Task.WhenAll(_samples.Values
            .Where(samples => samples.IsValueCreated).Select(samples => samples.Value));
    }

    private async Task PlayCoreAsync(AppSound sound, bool audibleWhenDeafened, CancellationToken token)
    {
        var file = FileName(sound);
        token.ThrowIfCancellationRequested();
        var samples = await _samples.GetOrAdd(sound, _ => new Lazy<Task<float[]>>(() => Task.Run(() =>
        {
            using var stream = typeof(MixerEventSoundPlayer).Assembly
                                   .GetManifestResourceStream($"Rokat.Sounds.{file}.wav") ??
                               throw new InvalidOperationException($"The recorded sound {file} is unavailable.");
            return mixer.DecodeSound(stream);
        }, CancellationToken.None))).Value.WaitAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        await mixer.PlaySoundAsync(Lane(sound), samples, audibleWhenDeafened, token).ConfigureAwait(false);
    }

    internal static string Lane(AppSound sound)
    {
        return sound switch
        {
            AppSound.Message or AppSound.Mention => "message",
            AppSound.ParticipantJoin or AppSound.ParticipantLeave => "participant",
            AppSound.MicOn or AppSound.MicOff => "microphone",
            AppSound.DeafenOn or AppSound.DeafenOff => "deafen",
            AppSound.PttActivate or AppSound.PttDeactivate => "ptt",
            AppSound.StreamStart or AppSound.StreamStop => "stream",
            AppSound.ViewerJoin or AppSound.ViewerLeave => "viewer",
            AppSound.Moderation => "moderation",
            AppSound.IncomingRing or AppSound.OutgoingRing => "ring",
            _ => "voice"
        };
    }

    private static string FileName(AppSound sound)
    {
        return sound switch
        {
            AppSound.VoiceJoin => "voice-join",
            AppSound.VoiceLeave => "voice-leave",
            AppSound.Message => "message",
            AppSound.ParticipantJoin => "participant-join",
            AppSound.ParticipantLeave => "participant-leave",
            AppSound.MicOff => "mic-off",
            AppSound.MicOn => "mic-on",
            AppSound.DeafenOn => "deafen-on",
            AppSound.DeafenOff => "deafen-off",
            AppSound.Mention => "mention",
            AppSound.StreamStart => "stream-start",
            AppSound.StreamStop => "stream-stop",
            AppSound.ConnectionLost => "connection-lost",
            AppSound.ConnectionRestored => "connection-restored",
            AppSound.PttActivate => "ptt-activate",
            AppSound.PttDeactivate => "ptt-deactivate",
            AppSound.UserMoved => "user-moved",
            AppSound.IncomingRing => "incoming-ring",
            AppSound.OutgoingRing => "outgoing-ring",
            AppSound.ViewerJoin => "viewer-join",
            AppSound.ViewerLeave => "viewer-leave",
            AppSound.Moderation => "message",
            _ => throw new ArgumentOutOfRangeException(nameof(sound))
        };
    }
}
