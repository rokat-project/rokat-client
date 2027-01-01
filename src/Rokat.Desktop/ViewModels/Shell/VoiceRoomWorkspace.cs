using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia.Threading;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.Models.Voice;
using Rokat.Desktop.ViewModels.Video;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Tracks the current voice workspace, participants, preview visibility and the activity meter.</summary>
internal sealed class VoiceRoomWorkspace(Func<ServerContextEntry?> currentContext, Func<bool> selfSpeaking) : IDisposable
{
    private readonly HashSet<VoiceChannelItem> _rooms = [];
    private Voice.VoiceViewModel? _voice;
    private VideoViewModel? _video;
    private bool _voiceRoomPreviewsVisible;
    private DispatcherTimer? _levelTimer;
    private long _lastTick;
    private bool _ringsNeedUpdate;

    public double SelfVoiceRingOpacity { get; private set; }

    public event Action? RefreshRequested;
    public event Action? SelfOpacityChanged;

    public bool Contains(VoiceChannelMemberItem participant) =>
        _rooms.Any(room => room.Participants.Contains(participant));

    public void Attach(Voice.VoiceViewModel? voice, IEnumerable<VoiceChannelItem> navigation)
    {
        if (!ReferenceEquals(_voice, voice) || !ReferenceEquals(_video, voice?.Video))
        {
            Detach();
            _voice = voice;
            _video = voice?.Video;
            if (voice is not null)
            {
                voice.CurrentVoiceChanged += OnWorkspaceVoiceChanged;
                voice.MicrophoneActivityChanged += OnWorkspaceVoiceChanged;
            }

            if (_video is { } video) video.PropertyChanged += OnWorkspaceVideoChanged;
        }

        var rooms = navigation.ToHashSet();
        foreach (var old in _rooms.Where(room => !rooms.Contains(room)).ToArray())
        {
            old.Participants.CollectionChanged -= OnWorkspaceRoomMembersChanged;
            _rooms.Remove(old);
        }

        foreach (var room in rooms.Where(room => !_rooms.Contains(room)))
        {
            _rooms.Add(room);
            room.Participants.CollectionChanged += OnWorkspaceRoomMembersChanged;
        }
    }

    private void Detach()
    {
        if (_voice is { } voice)
        {
            voice.CurrentVoiceChanged -= OnWorkspaceVoiceChanged;
            voice.MicrophoneActivityChanged -= OnWorkspaceVoiceChanged;
        }

        if (_video is { } video)
        {
            video.PropertyChanged -= OnWorkspaceVideoChanged;
            SetVoiceRoomPreviewVisibility(video, false);
        }

        _voice = null;
        _video = null;
    }

    public (string? ReturnName, string? ActiveSpeaker) Refresh(VoiceChannelItem? selectedRoom,
        bool showWorkspace, bool chatCovered)
    {
        var voice = _voice;
        StartMeter();
        var context = currentContext();
        var current = context is not null && voice?.CurrentVoiceServer == context.Key
            ? _rooms.FirstOrDefault(room => room.Summary.Id == voice.CurrentVoiceChannelId)
            : null;
        var returnName = current is { Summary.IsArchived: false } && voice?.HasVoice == true &&
                         (!showWorkspace || selectedRoom != current) ? current.Name : null;
        var preview = showWorkspace && !chatCovered && voice?.Video?.IsViewerFullscreen != true &&
                      current is not null && voice?.HasVoice == true &&
                      selectedRoom?.Summary.Id == voice.CurrentVoiceChannelId ? selectedRoom : null;
        if (voice?.Video is { } video) SetVoiceRoomPreviewVisibility(video, preview is not null);
        var speaker = VoiceRoomMedia.Apply(_rooms, context?.UserId, voice, current, preview);
        return (returnName, speaker);
    }

    private void SetVoiceRoomPreviewVisibility(VideoViewModel video, bool visible)
    {
        if (_voiceRoomPreviewsVisible == visible) return;
        _voiceRoomPreviewsVisible = visible;
        video.SetVoiceRoomPreviewsVisible(visible);
    }

    private void OnWorkspaceVoiceChanged(object? sender, EventArgs args)
    {
        RefreshRequested?.Invoke();
    }

    private void OnWorkspaceRoomMembersChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        RefreshRequested?.Invoke();
    }

    private void OnWorkspaceVideoChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(VideoViewModel.SelectedStream)
            or nameof(VideoViewModel.IsWatchingSelectedStream)
            or nameof(VideoViewModel.HasNoStreams) or nameof(VideoViewModel.Busy)
            or nameof(VideoViewModel.IsSelectedStreamPending) or nameof(VideoViewModel.IsViewerFullscreen))
            RefreshRequested?.Invoke();
    }

    private void RefreshLocalMicrophoneState(Voice.VoiceViewModel voice)
    {
        if (currentContext() is not { } context || voice.CurrentVoiceServer != context.Key ||
            voice.CurrentVoiceChannelId is not { } channelId) return;

        var room = _rooms.FirstOrDefault(item => item.Summary.Id == channelId);
        if (room?.Participants.FirstOrDefault(item => item.UserId == context.UserId) is { } member)
            member.UpdateLocalMicrophoneState(voice.GetLocalMicrophoneState(context.UserId));
    }

    private void StartMeter()
    {
        if (_voice?.HasVoice != true) return;
        // Room and participant updates can bring a previously drawn ring back into view.
        _ringsNeedUpdate = true;
        if (_levelTimer is null)
        {
            _levelTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _levelTimer.Tick += OnMeterTick;
        }

        if (_levelTimer.IsEnabled) return;
        _lastTick = Environment.TickCount64;
        _levelTimer.Start();
    }

    private void OnMeterTick(object? sender, EventArgs args)
    {
        var now = Environment.TickCount64;
        var elapsed = (now - _lastTick) / 1000d;
        _lastTick = now;
        var voice = _voice;
        var participants = voice?.Participants;
        var hasSpeaker = voice is { HasVoice: true, HasSpeakingParticipants: true };
        var pollPushToTalk = voice is { HasVoice: true, PushToTalk: true };
        if (pollPushToTalk) RefreshLocalMicrophoneState(voice!);

        if (!hasSpeaker && !_ringsNeedUpdate)
        {
            if (!pollPushToTalk) _levelTimer?.Stop();
            return;
        }

        var target = hasSpeaker && selfSpeaking() ? voice!.MicrophoneLevel : 0;
        var opacity = Math.Max(target, SelfVoiceRingOpacity - elapsed / 0.5);
        if (!SelfVoiceRingOpacity.Equals(opacity) || double.IsNaN(opacity))
        {
            SelfVoiceRingOpacity = opacity;
            SelfOpacityChanged?.Invoke();
        }

        var fading = opacity > 0;
        var currentVoiceRoom = voice?.HasVoice == true && voice.CurrentVoiceServer == currentContext()?.Key;
        var microphoneLevels = hasSpeaker ? voice!.GetParticipantMicrophoneLevels() : null;
        if (participants is not null)
            foreach (var participant in participants)
            {
                participant.UpdateVoiceLevel(microphoneLevels?.GetValueOrDefault(participant.UserId) ?? 0, elapsed);
                fading |= participant.VoiceRingOpacity > 0;
            }

        foreach (var room in _rooms)
        {
            var current = currentVoiceRoom && voice!.CurrentVoiceChannelId == room.Summary.Id;
            foreach (var member in room.Participants)
            {
                member.UpdateVoiceLevel(current && !member.IsConnecting
                    ? microphoneLevels?.GetValueOrDefault(member.UserId) ?? 0
                    : 0, elapsed);
                fading |= member.VoiceRingOpacity > 0;
            }
        }

        _ringsNeedUpdate = fading;
        if (!hasSpeaker && !fading && !pollPushToTalk) _levelTimer?.Stop();
    }

    public void Dispose()
    {
        if (_levelTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= OnMeterTick;
            _levelTimer = null;
        }

        Detach();
        foreach (var room in _rooms)
            room.Participants.CollectionChanged -= OnWorkspaceRoomMembersChanged;
        _rooms.Clear();
    }
}
