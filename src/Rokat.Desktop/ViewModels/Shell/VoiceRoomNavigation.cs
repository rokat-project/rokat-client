using Rokat.Client.Core.Connections;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Voice;
using Rokat.Desktop.Services.Profiles;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Serializes room choices and keeps the local participant in the pending or confirmed room.</summary>
internal sealed class VoiceRoomNavigation(
    Func<Voice.VoiceViewModel?> currentVoice,
    Func<ServerContextEntry?> currentServer,
    Func<IEnumerable<VoiceChannelItem>> rooms,
    CancellationToken lifetime)
{
    private JoinRequest? _pending;
    private JoinRequest? _lastRequest;
    private bool _processing;

    public event Action? SelectionChanged;

    public bool IsConnecting => _pending is { } request &&
                                         request.LeaveVersion == currentVoice()?.LeaveRequestVersion &&
                                         request.Server == currentServer()?.Key;

    public async Task<bool> JoinAsync(ChannelSummary? channel, ProfileSession? profile, string displayName,
        CancellationToken cancellationToken)
    {
        if (lifetime.IsCancellationRequested || cancellationToken.IsCancellationRequested || currentVoice() is not { } voice ||
            currentServer() is not { IsConnected: true } entry || channel is null ||
            rooms().FirstOrDefault(item => item.Summary.Id == channel.Id)?.Summary is not
            { IsArchived: false } current) return false;
        if (_pending is { } pending && IsCurrent(pending) &&
            pending.Channel.Id == current.Id &&
            (pending.CancellationToken == lifetime || pending.CancellationToken == cancellationToken))
            return await pending.Completion.Task.WaitAsync(cancellationToken);
        if (!_processing && voice.CurrentVoiceServer == entry.Key &&
            voice.CurrentVoiceChannelId == current.Id) return true;
        // A click that cannot start a join must not replace the last failure. Pending joins can still be superseded.
        if (!_processing && (voice.Busy || !VoiceChannelItem.AllowsJoin(current))) return false;
        var local = new VoiceParticipantResponse(entry.UserId, displayName, Guid.Empty, string.Empty,
            profile?.Profile?.AvatarVersion ?? 0);
        var queuedRequest = new JoinRequest(entry.Key, current, voice.LeaveRequestVersion,
            new VoiceChannelMemberItem(local, profile, current.Id, true), cancellationToken);
        var completion = queuedRequest.Completion.Task;
        var processQueue = !_processing;
        if (processQueue) _processing = true;
        try
        {
            _pending?.Completion.TrySetResult(false);
            _pending = queuedRequest;
            _lastRequest = queuedRequest;
            voice.CancelPendingJoinAttempt();
            SelectionChanged?.Invoke();
            if (!processQueue) return await completion.WaitAsync(cancellationToken);

            while (_pending is { } request)
            {
                if (!IsCurrent(request)) break;
                var target = rooms().FirstOrDefault(item => item.Summary.Id == request.Channel.Id)
                    ?.Summary;
                if (target is not { IsArchived: false } || voice.Busy) break;
                voice.SelectedChannel = target;
                var error = IsCurrent(request) && voice.JoinCommand.CanExecute(null)
                    ? await voice.JoinSelectedChannelAsync(request.CancellationToken)
                    : null;
                var currentRequest = IsCurrent(request);
                var joined = currentRequest &&
                             voice.CurrentVoiceServer == request.Server &&
                             voice.CurrentVoiceChannelId == request.Channel.Id;
                if (currentRequest && !joined) request.Error = error;
                request.Completion.TrySetResult(joined);
                if (ReferenceEquals(_pending, request)) _pending = null;
            }
        }
        finally
        {
            if (processQueue)
            {
                _pending?.Completion.TrySetResult(false);
                _pending = null;
                _processing = false;
                SelectionChanged?.Invoke();
            }
        }

        return await completion.WaitAsync(cancellationToken);

        bool IsCurrent(JoinRequest request) =>
            ReferenceEquals(_pending, request) && ReferenceEquals(currentVoice(), voice) &&
            !lifetime.IsCancellationRequested && !request.CancellationToken.IsCancellationRequested &&
            voice.LeaveRequestVersion == request.LeaveVersion &&
            currentServer() is { IsConnected: true } active && active.Key == request.Server;
    }

    public void RefreshSelection()
    {
        var server = currentServer();
        var activeKey = server?.Key;
        var activeVoice = currentVoice();
        var pending = _pending is { } request && request.LeaveVersion == activeVoice?.LeaveRequestVersion
            ? request
            : null;
        // Temporary creation and server-driven moves can establish a session without a navigation request.
        // A previous leave only retires that particular admission.
        var confirmed = activeVoice?.CurrentVoiceSession is { } session && session.Server == activeKey &&
                        session.SessionId != activeVoice.LeavingVoiceSessionId
            ? session
            : null;
        var last = _lastRequest is { } local && local.Server == activeKey ? local : null;
        var joining = pending?.Server == activeKey ? pending : null;
        var currentChannelId = joining?.Channel.Id ?? confirmed?.ChannelId;
        if (_lastRequest is { Error: not null } failed &&
            (last is null || failed.LeaveVersion != activeVoice?.LeaveRequestVersion ||
             failed.Channel.Id == confirmed?.ChannelId))
            failed.Error = null;
        foreach (var item in rooms())
        {
            var selected = currentChannelId is { } id && item.Summary.Id == id;
            item.IsConnected = confirmed?.ChannelId == item.Summary.Id;
            item.IsJoining = joining?.Channel.Id == item.Summary.Id;
            item.JoinError = last?.Channel.Id == item.Summary.Id ? last.Error : null;
            item.JoinAvailable = item.HasJoinError && pending is null && server?.IsConnected == true &&
                                 activeVoice is { Busy: false };
            item.SetLocalPlacement(currentChannelId.HasValue ? server?.UserId : null,
                !selected || server is null ? null :
                joining?.PendingParticipant ?? item.ConnectedParticipant(server.UserId, server.DisplayName),
                item.IsConnected ? confirmed?.SessionId : null);
        }
    }

    /// <summary>Tracks a queued room choice and its outcome for the caller.</summary>
    private sealed record JoinRequest(
        ServerContextKey Server,
        ChannelSummary Channel,
        long LeaveVersion,
        VoiceChannelMemberItem PendingParticipant,
        CancellationToken CancellationToken)
    {
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TextValue? Error { get; set; }
    }
}
