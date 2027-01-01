using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Models.Voice;
using Rokat.Media;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Connects room participants to an explicit screen viewer and microphone-only avatar activity.</summary>
public sealed partial class MainWindowViewModel
{
    private readonly VoiceRoomWorkspace _voiceWorkspace;
    public double SelfVoiceRingOpacity => _voiceWorkspace.SelfVoiceRingOpacity;

    public bool IsSelfVoiceConnecting => _voiceNavigation.IsConnecting;

    public bool IsSelfVoiceSpeaking => !IsSelfVoiceConnecting && Voice is { Muted: false, Deafened: false } voice &&
                                       voice.CurrentVoiceServer == ActiveContext?.Key &&
                                       voice.Participants.Any(item => item is { IsLocal: true, IsSpeaking: true });

    [RelayCommand(CanExecute = nameof(CanExecuteOpenPublisher))]
    private void OpenPublisher()
    {
        if (Voice?.Video is not { } video || !video.OpenPublishPanelCommand.CanExecute(null)) return;
        video.OpenPublishPanelCommand.Execute(null);
    }

    private bool CanExecuteOpenPublisher()
    {
        return Voice?.Video?.OpenPublishPanelCommand.CanExecute(null) == true;
    }

    private bool CanExecuteWatchParticipantStream(VoiceChannelMemberItem? participant)
    {
        return participant?.CanWatch == true && Voice?.Video?.Busy != true;
    }

    private void AttachVoiceWorkspace()
    {
        _voiceWorkspace.Attach(Voice, VoiceNavigationChannels);
        RefreshRoomMediaState();
    }

    private void RefreshRoomMediaState()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RefreshRoomMediaState);
            return;
        }

        if (_lifetime.IsCancellationRequested) return;
        OnPropertyChanged(nameof(IsSelfVoiceSpeaking));
        (VoiceRoomReturnName, ActiveSpeakerName) =
            _voiceWorkspace.Refresh(SelectedVoiceRoom, ShowVoiceRoomWorkspace, IsChatCovered);
        WatchParticipantStreamCommand.NotifyCanExecuteChanged();
        OpenPublisherCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanExecuteWatchParticipantStream))]
    private async Task WatchParticipantStreamAsync(VoiceChannelMemberItem? participant)
    {
        if (participant is null || Voice?.Video is not { } video || !participant.CanWatch
            || ActiveContext?.Key != Voice.CurrentVoiceServer || participant.ChannelId != Voice.CurrentVoiceChannelId
            || !_voiceWorkspace.Contains(participant)) return;
        var local = Voice.Participants.Any(item => item.IsLocal && item.UserId == participant.UserId);
        var stream = video.RemoteStreams.OrderByDescending(item => item.Source == MediaTrackSource.Screen)
            .FirstOrDefault(item => local ? item.IsLocal : !item.IsLocal && item.Identity == participant.Identity);
        if (stream is null) return;
        if (participant.IsWatching)
        {
            if (video.IsViewerDetached) video.ReturnViewerCommand.Execute(null);
            video.ExpandViewerCommand.Execute(null);
        }
        else
        {
            await video.WatchParticipantStreamAsync(participant.Identity, stream.Source, stream.TrackId);
        }

        RefreshRoomMediaState();
    }
}
