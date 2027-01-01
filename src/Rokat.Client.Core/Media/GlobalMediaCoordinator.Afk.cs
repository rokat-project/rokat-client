using Rokat.Client.Core.Connections;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Core.Media;

/// <summary>Projects server-confirmed AFK membership and follows only explicit moderator moves back to media rooms.</summary>
public sealed partial class GlobalMediaCoordinator
{
    public async Task ApplyAfkStateAsync(ServerContextKey server, Guid sessionId, AfkStateResponse state,
        CancellationToken ct = default)
    {
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        await _operations.WaitAsync(operation.Token).ConfigureAwait(false);
        try
        {
            if (CurrentVoice is not { } current || current.Server != server || current.SessionId != sessionId) return;
            lock (_requestSync)
            {
                if (_closeRequested || _pendingJoin is not null)
                    return;
                _synchronizationCancellation = operation;
            }

            await ApplyAfkStateCoreAsync(state, operation.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_requestSync)
            {
                if (ReferenceEquals(_synchronizationCancellation, operation))
                    _synchronizationCancellation = null;
            }

            _changingRoom = false;
            _operations.Release();
        }
    }

    private async Task ApplyAfkStateCoreAsync(AfkStateResponse state, CancellationToken ct)
    {
        var current = CurrentVoice;
        if (current is null || _entry is not { } entry) return;
        if (!OwnsVoice(entry))
        {
            await EndDeniedCoreAsync("SessionRevoked").ConfigureAwait(false);
            return;
        }
        var loginToken = _voiceAccessToken!;
        if (current.IsAfk && state.MovedToChannelId is { } destination)
        {
            if (destination == Guid.Empty || string.IsNullOrWhiteSpace(state.MovedToChannelName))
                throw new Transport.AppApiException(Transport.AppApiError.InvalidResponse);
            _moderatorMovePending = true;
            _changingRoom = true;
            State = GlobalMediaState.Reconnecting;
            PublishChanged();
            var grant = await _api.RecoverMediaSessionAsync(entry.ServerAddress, loginToken, destination,
                current.SessionId, _lifetime.Token).ConfigureAwait(false);
            _grant = grant;
            try
            {
                ct.ThrowIfCancellationRequested();
                RequireSameLogin(entry, loginToken);
                CurrentVoice = new CurrentVoiceSession(entry.Key, entry.ServerName, grant.ChannelId,
                    state.MovedToChannelName,
                    grant.SessionId, grant.RoomId);
                await TryConnectGrantCoreAsync(grant, fastRecovery: false, new MediaJoinProgress(), ct).ConfigureAwait(false);
                await RefreshPresenceCoreAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                ErrorCode = await CloseCurrentCoreAsync().ConfigureAwait(false);
                State = GlobalMediaState.Idle;
                PublishChanged();
                throw;
            }

            State = GlobalMediaState.Connected;
            ErrorCode = null;
            PublishChanged();
            return;
        }

        if (state.Placement is not { } placement)
        {
            if (!current.IsAfk) return;

            _changingRoom = true;
            await CloseCurrentCoreAsync(false).ConfigureAwait(false);
            State = GlobalMediaState.Idle;
            ErrorCode = null;
            PublishChanged();

            return;
        }

        if (placement.SessionId != current.SessionId) return;
        if (!current.IsAfk)
        {
            _changingRoom = true;
            await CloseCurrentCoreAsync(false).ConfigureAwait(false);
            _voiceAccessToken = loginToken;
            _entry = entry;
            entry.PropertyChanged += OnContextChanged;
        }

        CurrentVoice = new CurrentVoiceSession(entry.Key, entry.ServerName, placement.ChannelId, placement.Name,
            placement.SessionId,
            string.Empty, true);
        State = GlobalMediaState.Connected;
        ErrorCode = null;
        PublishChanged();
    }
}
