using Rokat.Client.Core.Audio;
using Rokat.Media;

namespace Rokat.Client.Core.Media;

/// <summary>Emits cues for confirmed voice transitions while treating reconnect membership as a fresh snapshot.</summary>
public sealed partial class GlobalMediaCoordinator
{
    private readonly Lock _soundSync = new();
    private CurrentVoiceSession? _soundVoice;
    private GlobalMediaState _soundState;
    private HashSet<Guid> _soundParticipants = [];
    private bool _soundConnectionLost;
    private bool _moderatorMovePending;

    public event Action<AppSound>? SoundRequested;

    private bool CanSoundOwnVoiceAction =>
        Volatile.Read(ref _disposed) == 0 && !_closeRequested && !_changingRoom &&
        State == GlobalMediaState.Connected &&
        (CurrentVoice is { IsAfk: false } ||
         (_directCall is not null && _directCallCommands is { IsCancellationRequested: false } &&
          _session.State == MediaConnectionState.Connected));

    private void PublishVoiceSounds()
    {
        List<AppSound> sounds = [];
        lock (_soundSync)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            var voice = CurrentVoice;
            var state = State;
            switch (state)
            {
                case GlobalMediaState.Connected when voice is not null:
                    {
                        var sameRoom = _soundVoice is { } previous && previous.Server == voice.Server &&
                                       previous.ChannelId == voice.ChannelId;
                        var participants = Participants.Where(item => item.UserId != _entry?.UserId)
                            .Select(item => item.UserId).ToHashSet();
                        if (_soundVoice is null)
                        {
                            if (!voice.IsAfk) sounds.Add(AppSound.VoiceJoin);
                        }
                        else if (!sameRoom)
                        {
                            sounds.Add(AppSound.UserMoved);
                        }
                        else if (_soundConnectionLost)
                        {
                            sounds.Add(AppSound.ConnectionRestored);
                        }
                        else if (_soundState == GlobalMediaState.Connected && !IsDeafened)
                        {
                            if (!participants.IsSubsetOf(_soundParticipants)) sounds.Add(AppSound.ParticipantJoin);
                            if (!_soundParticipants.IsSubsetOf(participants)) sounds.Add(AppSound.ParticipantLeave);
                        }

                        _soundVoice = voice;
                        _soundParticipants = participants;
                        _soundConnectionLost = false;
                        _moderatorMovePending = false;
                        break;
                    }
                case GlobalMediaState.Reconnecting when _soundVoice is not null &&
                     !_changingRoom && !_soundConnectionLost && !_moderatorMovePending && !_soundVoice.IsAfk:
                    _soundConnectionLost = true;
                    sounds.Add(AppSound.ConnectionLost);
                    break;
                case GlobalMediaState.Idle or GlobalMediaState.Joining or GlobalMediaState.Failed:
                    if (_soundVoice is { IsAfk: false } && !_soundConnectionLost)
                        sounds.Add(state == GlobalMediaState.Failed ? AppSound.ConnectionLost : AppSound.VoiceLeave);
                    _soundVoice = null;
                    _soundParticipants.Clear();
                    _soundConnectionLost = false;
                    _moderatorMovePending = false;
                    break;
            }

            _soundState = state;
        }

        foreach (var sound in sounds) SoundRequested?.Invoke(sound);
    }
}
