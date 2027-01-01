using System.Collections.ObjectModel;
using Avalonia.Threading;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Services.Profiles;
using Serilog.Events;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Owns server-wide voice snapshots independently of the room selected for local media.</summary>
public sealed partial class TextChatViewModel
{
    private readonly IMediaSessionApi _voicePresenceApi;
    private readonly SnapshotRefreshWorker<VoicePresenceResponse> _voicePresenceRefresh;
    private readonly VoicePresenceSnapshots _voicePresence = new();
    public ObservableCollection<Models.Voice.VoiceChannelItem> VoiceChannels { get; } = [];

    private void RefreshVoiceChannels(IEnumerable<ChannelSummary> channels)
    {
        var existing = VoiceChannels.ToDictionary(item => item.Summary.Id);
        var rooms = channels.Where(channel => channel is { Type: ChannelType.Voice, IsArchived: false }).ToArray();
        var ids = rooms.Select(room => room.Id).ToHashSet();
        for (var index = VoiceChannels.Count - 1; index >= 0; index--)
            if (!ids.Contains(VoiceChannels[index].Summary.Id))
            {
                ForgetVoiceSnapshot(VoiceChannels[index].Summary.Id);
                VoiceChannels.RemoveAt(index);
            }

        var added = false;
        var position = 0;
        foreach (var room in rooms)
        {
            if (existing.TryGetValue(room.Id, out var item)) item.UpdateSummary(room);
            else item = new Models.Voice.VoiceChannelItem(room, ProfileSession);
            var previous = VoiceChannels.IndexOf(item);
            if (previous < 0)
            {
                VoiceChannels.Insert(position, item);
                added = true;
            }
            else if (previous != position) VoiceChannels.Move(previous, position);
            position++;
        }

        if (added && _voicePresence.Epoch != Guid.Empty) _voicePresenceRefresh.RequestRefresh();
    }

    private void InvalidateVoicePresence(string state = "Recovering")
    {
        PauseVoicePresence();
        _voicePresence.Reset();
        foreach (var channel in VoiceChannels)
        {
            ForgetVoiceSnapshot(channel.Summary.Id);
            channel.ClearPresence(state);
        }

    }

    private void PauseVoicePresence()
    {
        _voicePresenceRefresh.Pause();
    }

    private void StartVoicePresence()
    {
        if (!IsAvailable || _lifetimeToken.IsCancellationRequested ||
            _coordinator.State != TextConnectionState.Connected) return;
        _voicePresenceRefresh.Start(_featureAccessToken, _lifetimeToken);
    }

    private void OnVoicePresenceChanged(TextChannelCoordinator coordinator, VoicePresenceChanged notice)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetimeToken.IsCancellationRequested || coordinator.State != TextConnectionState.Connected ||
                VoiceChannels.FirstOrDefault(channel => channel.Summary.Id == notice.ChannelId) is not { } room)
                return;
            var snapshot = notice.Snapshot;
            if (_voicePresence.IsAnchored(snapshot.Epoch))
            {
                ApplyVoiceSnapshot(room, snapshot);
                return;
            }

            // Keep events until an authenticated baseline anchors their epoch.
            if (_voicePresence.Queue(snapshot) && _voicePresence.Epoch != Guid.Empty)
                _voicePresenceRefresh.RequestRefresh();
            StartVoicePresence();
        });
    }

    private void ApplyVoiceSnapshot(Models.Voice.VoiceChannelItem room, VoiceChannelPresenceDto snapshot)
    {
        var accepted = _voicePresence.Apply(snapshot);
        if (!ReferenceEquals(accepted, snapshot))
        {
            room.Apply(accepted);
            return;
        }
        ProfileSession?.ReplaceScope(VoiceAvatarScope(snapshot.ChannelId), snapshot.Participants.Select(participant =>
            new AvatarReference(participant.UserId, participant.AvatarVersion, participant.AvatarVersion > 0)));
        room.Apply(snapshot);
        _voiceMessageRoom?.ApplyVoicePresence(
            new ServerContextKey(SessionContext.InstanceId, SessionContext.ServerAddress), snapshot);
    }

    private void ApplyVoiceBaseline(VoicePresenceResponse snapshot)
    {
        var rooms = snapshot.Channels.ToDictionary(room => room.ChannelId);
        _voicePresence.Anchor(snapshot);
        foreach (var channel in VoiceChannels)
        {
            var channelId = channel.Summary.Id;
            if (rooms.TryGetValue(channelId, out var room))
            {
                room = _voicePresence.MergePending(room);
                ApplyVoiceSnapshot(channel, room);
            }
            else
            {
                ForgetVoiceSnapshot(channelId);
                channel.ClearPresence("Unavailable");
            }
        }

        _voicePresence.CompleteBaseline();
    }

    private void ForgetVoiceSnapshot(Guid channelId)
    {
        _voicePresence.Forget(channelId);
        ProfileSession?.ClearScope(VoiceAvatarScope(channelId));
    }

    private static string VoiceAvatarScope(Guid channelId) => $"voice:{channelId:N}";

    private async Task<VoicePresenceResponse?> CheckVoicePresenceAsync(string token, CancellationToken ct)
    {
        var revisions = await _voicePresenceApi.GetVoicePresenceRevisionsAsync(SessionContext.ServerAddress, token, ct)
            .ConfigureAwait(false);
        var needsSnapshot = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var known = revisions.Channels.ToDictionary(room => room.ChannelId);
            return VoiceChannels.Any(room =>
            {
                var id = room.Summary.Id;
                var hasSnapshot = _voicePresence.TryGet(id, out var snapshot);
                if (!known.TryGetValue(id, out var revision)) return hasSnapshot;
                return !hasSnapshot || snapshot!.Epoch != revision.Epoch || snapshot.Revision < revision.Revision;
            });
        }, DispatcherPriority.Background, ct);
        return needsSnapshot
            ? await _voicePresenceApi.GetVoicePresenceAsync(SessionContext.ServerAddress, token, ct)
                .ConfigureAwait(false)
            : null;
    }

    private SnapshotRefreshWorker<VoicePresenceResponse> CreateVoicePresenceRefresh()
    {
        return new SnapshotRefreshWorker<VoicePresenceResponse>(
            (token, ct) => _voicePresenceApi.GetVoicePresenceAsync(SessionContext.ServerAddress, token, ct),
            token => token == _featureAccessToken && _coordinator.State == TextConnectionState.Connected,
            ApplyVoiceBaseline,
            exception =>
            {
                _logger.WriteSafeFailure(exception, "VoicePresenceSnapshot", LogEventLevel.Debug);
                if (IsAccessDenied(exception)) InvalidateVoicePresence("Unavailable");
                else
                    foreach (var room in VoiceChannels)
                        room.MarkPresenceStale();
            },
            TimeSpan.FromSeconds(15), CheckVoicePresenceAsync);
    }

    private Task StopVoicePresenceAsync()
    {
        return _voicePresenceRefresh.StopAsync();
    }
}
