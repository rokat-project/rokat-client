using Rokat.Desktop.Models.Voice;
using Rokat.Desktop.ViewModels.Video;
using Rokat.Media;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Matches room members to their participant, stream and microphone state for one UI update.</summary>
internal static class VoiceRoomMedia
{
    public static string? Apply(IEnumerable<VoiceChannelItem> rooms, Guid? localUserId, Voice.VoiceViewModel? voice,
        VoiceChannelItem? currentRoom, VoiceChannelItem? previewRoom)
    {
        var video = voice?.Video;
        var hasCurrentRoom = currentRoom is not null;
        string? activeSpeaker = null;
        Dictionary<string, RemoteStreamTileViewModel>? streamsByIdentity = null;
        RemoteStreamTileViewModel? localStream = null;
        Dictionary<string, IReadOnlyList<MediaRemoteTrack>>? tracksByIdentity = null;
        if (hasCurrentRoom)
        {
            tracksByIdentity = voice!.RemoteTracks.Where(track => !string.IsNullOrEmpty(track.ParticipantIdentity))
                .GroupBy(track => track.ParticipantIdentity, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<MediaRemoteTrack>)[.. group],
                    StringComparer.Ordinal);
            if (video is not null)
            {
                streamsByIdentity = new Dictionary<string, RemoteStreamTileViewModel>(StringComparer.Ordinal);
                foreach (var stream in video.RemoteStreams)
                {
                    if (stream.Source is not (MediaTrackSource.Screen or MediaTrackSource.Camera)) continue;
                    if (stream.IsLocal)
                    {
                        if (localStream is null ||
                            (localStream.Source == MediaTrackSource.Camera && stream.Source == MediaTrackSource.Screen))
                            localStream = stream;
                        continue;
                    }

                    if (!streamsByIdentity.TryGetValue(stream.Identity, out var selectedStream) ||
                        (selectedStream.Source == MediaTrackSource.Camera && stream.Source == MediaTrackSource.Screen))
                        streamsByIdentity[stream.Identity] = stream;
                }
            }
        }

        var voiceParticipants = hasCurrentRoom
            ? voice!.Participants.GroupBy(item => item.UserId)
                .ToDictionary(group => group.Key, group => (
                    group.Any(item => item.IsWatchingOwnStream),
                    group.Any(item => item.IsSpeaking),
                    group.First().IsDeafened))
            : null;

        foreach (var room in rooms)
        {
            var current = room.Summary.Id == currentRoom?.Summary.Id;
            foreach (var member in room.Participants)
            {
                member.IsLocalUser = localUserId == member.UserId;
                var local = current && member.IsLocalUser;
                RemoteStreamTileViewModel? stream = null;
                if (current)
                    stream = local ? localStream : streamsByIdentity?.GetValueOrDefault(member.Identity);
                var mediaTracks = current && !local
                    ? tracksByIdentity?.GetValueOrDefault(member.Identity) ?? []
                    : [];
                VoiceMicrophoneState? microphoneState = !current
                    ? null
                    : local
                        ? voice!.GetLocalMicrophoneState(member.UserId)
                        : voice!.GetParticipantMicrophoneState(member.UserId, member.Identity);
                bool? isLive = current
                    ? local
                        ? localStream?.Source is MediaTrackSource.Camera or MediaTrackSource.Screen ||
                          video?.ScreenPublishing == true
                        : mediaTracks.Any(track => track.Source is MediaTrackSource.Camera or MediaTrackSource.Screen)
                    : null;
                var hasScreen = current
                    ? mediaTracks.Any(track => track.Source == MediaTrackSource.Screen) ||
                      stream?.Source == MediaTrackSource.Screen || (local && video?.ScreenPublishing == true)
                    : member.ServerHasScreenStream;
                member.ScreenStreamPreview = ReferenceEquals(room, previewRoom) && stream?.Source == MediaTrackSource.Screen
                    ? stream
                    : null;
                var watching = stream is not null && video?.SelectedStream?.TrackId == stream.TrackId;
                var canWatch = current && stream is not null && video?.Busy != true;
                (bool IsWatchingOwnStream, bool IsSpeaking, bool IsDeafened) participantState = default;
                var hasParticipantState = voiceParticipants?.TryGetValue(member.UserId, out participantState) == true;
                member.IsWatchingOwnStream = current && hasParticipantState && participantState.IsWatchingOwnStream;
                var speaking = current && hasParticipantState && participantState.IsSpeaking;
                if (speaking && !local && voice?.HasVoice == true) activeSpeaker ??= member.DisplayName;
                var deafened = current
                    ? local
                        ? voice!.Deafened
                        : hasParticipantState
                            ? participantState.IsDeafened
                            : member.ServerIsDeafened
                    : member.ServerIsDeafened;
                member.ApplyMediaState(speaking, deafened, hasScreen, canWatch, watching,
                    !current ? "VideoJoinFirst"
                    : video?.Busy == true ? "VideoWatchConnecting"
                    : "VideoWatchStream", microphoneState, isLive);
            }
        }

        return activeSpeaker;
    }
}
