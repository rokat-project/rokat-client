using Rokat.Client.Core.Audio;

namespace Rokat.Client.Core.Media;

public sealed record VideoSoundCue(AppSound Sound, bool IsNotification);

/// <summary>Announces confirmed screen and viewer changes while treating room and reconnect membership as silent baselines.</summary>
public sealed class VideoSoundPolicy
{
    private CurrentVoiceSession? _session;
    private HashSet<string> _remoteScreens = new(StringComparer.Ordinal);
    private HashSet<Guid> _viewers = [];
    private bool _screenPublishing;
    private string? _watchedScreenIdentity;
    private bool _baselineRequired = true;

    public void InvalidateBaseline()
    {
        _baselineRequired = true;
    }

    public void WatchScreen(string? identity)
    {
        _watchedScreenIdentity = identity;
    }

    public IReadOnlyList<VideoSoundCue> Observe(CurrentVoiceSession? session, GlobalMediaState state,
        VoiceChannelStateResponse? presence, bool screenPublishing, string? localIdentity,
        string? selectedScreenIdentity)
    {
        if (state != GlobalMediaState.Connected || session is not { IsAfk: false } ||
            presence is null || presence.ChannelId != session.ChannelId)
        {
            _baselineRequired = true;
            return [];
        }

        var screens = presence.Participants.Where(participant => participant.SessionId != session.SessionId &&
                                                                 participant.PublishedSources?.Contains("screen_share",
                                                                     StringComparer.Ordinal) == true)
            .Select(participant => participant.Identity).ToHashSet(StringComparer.Ordinal);
        var viewers = screenPublishing && localIdentity is not null
            ? presence.Participants.Where(participant => participant.SessionId != session.SessionId &&
                                                         participant.WatchingScreenIdentity == localIdentity)
                .Select(participant => participant.UserId).ToHashSet()
            : [];
        List<VideoSoundCue> cues = [];
        var baseline = _baselineRequired || _session is null || _session.Server != session.Server ||
                       _session.ChannelId != session.ChannelId || _session.SessionId != session.SessionId ||
                       _session.RoomId != session.RoomId;
        if (baseline)
        {
            _watchedScreenIdentity = selectedScreenIdentity;
        }
        else
        {
            if (screenPublishing != _screenPublishing)
                cues.Add(new VideoSoundCue(screenPublishing ? AppSound.StreamStart : AppSound.StreamStop, false));
            if (screens.Except(_remoteScreens).Any())
                cues.Add(new VideoSoundCue(AppSound.StreamStart, true));
            if (_watchedScreenIdentity is { } watched && _remoteScreens.Contains(watched) && !screens.Contains(watched))
            {
                cues.Add(new VideoSoundCue(AppSound.StreamStop, true));
                _watchedScreenIdentity = null;
            }

            // Stopping the publication is one stream stop, rather than mass viewer departures.
            if (screenPublishing && _screenPublishing)
            {
                if (viewers.Except(_viewers).Any()) cues.Add(new VideoSoundCue(AppSound.ViewerJoin, true));
                if (_viewers.Except(viewers).Any()) cues.Add(new VideoSoundCue(AppSound.ViewerLeave, true));
            }
        }

        _baselineRequired = false;
        _session = session;
        _screenPublishing = screenPublishing;
        _remoteScreens = screens;
        _viewers = viewers;
        return cues;
    }
}
