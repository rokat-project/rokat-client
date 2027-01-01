using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.DirectMessages;
using Rokat.Client.Core.Transport;
using Rokat.Client.Transport.Realtime;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Authorizes the live, encrypted signaling for personal file transfers.</summary>
internal sealed partial class DirectMessageInbox
{
    // File offers are UTF-8 JSON inside an encrypted JSON frame, never HTML. Use the same encoder
    // at both layers so nested quotes and non-ASCII file names do not consume most of the signal.
    internal static DirectMessageJsonContext FileOfferJson { get; } = new(
        new JsonSerializerOptions(DirectMessageJsonContext.Default.Options)
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });

    // Reserve space for the device signatures, nested JSON and Olm envelope on every destination.
    internal static bool FitsFileOffer(string serialized) =>
        JsonEncodedText.Encode(serialized, FileOfferJson.Options.Encoder).EncodedUtf8Bytes.Length <=
        DirectMessageLimits.MaxSignalCharacters * 3 / 4 - 3072;

    private readonly Lock _transferPublication = new();
    private volatile DirectFileTransfer? _activeFile;
    private volatile DirectFileOverview? _fileOverview;

    internal bool HasActiveFile => _activeFile is not null;

    public DirectFileOverview? Transfer(Guid peerId) => _fileOverview is { } file && file.Conversation.PeerId == peerId
        ? file : null;

    internal DirectFileNotification? GetFileOfferNotification(Guid peerId)
    {
        var state = _publishedState;
        return _context?.SessionToken is not null &&
               Transfer(peerId) is { Incoming: true, State: DirectFileState.Offered } offer &&
               state.Conversations.GetValueOrDefault(peerId) is { IsDeleted: false, Blocked: false, Muted: false } peer
            ? new DirectFileNotification(offer, peer.DisplayName) : null;
    }

    public IReadOnlyList<DirectMessageSavedFile> SavedFiles(Guid peerId) =>
        _publishedState.Conversations.GetValueOrDefault(peerId)?.Files ?? [];

    internal void ApplyFileInvitationChanged(DirectInvitationNotice notice)
    {
        var transfer = _activeFile;
        if (transfer is null || transfer.Id != notice.InvitationId ||
            notice.State is DirectInvitationState.Ringing or DirectInvitationState.Unavailable) return;
        if (transfer.Incoming && notice.AcceptedInboxId != Guid.Empty && InboxId != notice.AcceptedInboxId)
        {
            transfer.AcceptedElsewhere = true;
            transfer.Cancel();
            return;
        }
        if (notice.AcceptedDeviceName is not null) transfer.AcceptedDeviceName = notice.AcceptedDeviceName;
        if (notice.State == DirectInvitationState.Accepted)
        {
            if (!transfer.Incoming && _directories.TryGetValue(transfer.PeerId, out var directory) &&
                     directory.Devices.FirstOrDefault(candidate => candidate.InboxId == notice.AcceptedInboxId) is { } device)
            {
                transfer.SetPeer(device);
            }
        }
        else transfer.Cancel(notice.State switch
        {
            DirectInvitationState.Declined => DirectFileState.Declined,
            DirectInvitationState.Expired => DirectFileState.Failed,
            _ => DirectFileState.Cancelled
        });
    }

    public Task OfferFilesAsync(Guid peerId, string[] paths, CancellationToken token) => ExclusiveAsync(async () =>
    {
        if (RequireConversation(peerId).IsDeleted) throw new DirectMessageActionException("Диалог недоступен.");
        if (_activeFile is not null) throw new DirectMessageActionException("Одна передача файла уже выполняется.");
        if (paths.Length is 0 or > DirectFileBatch.MaximumCount)
            throw new DirectMessageActionException(_getText("DirectMessagesFileListTooLong"));
        var context = RequireContext();
        var sources = new List<FileStream>(paths.Length);
        DirectFileTransfer? transfer = null;
        try
        {
            await Task.Run(() =>
            {
                foreach (var path in paths)
                {
                    token.ThrowIfCancellationRequested();
                    sources.Add(DirectMessageFileTransferCoordinator.OpenSource(path));
                }
            }, token).ConfigureAwait(false);
            var peer = await ReadPeerAsync(context, peerId, token).ConfigureAwait(false);
            var device = peer.Devices.FirstOrDefault(item => item.IsOnline);
            if (device is null) throw new DirectMessageActionException(_getText("DirectMessagesFilePeerOffline"));
            if (peer.IsBlocked || _hub is not { IsConnected: true })
                throw new DirectMessageActionException(_getText("DirectMessagesFileUnavailable"));
            _ = RequirePinnedTarget(peerId, device.InboxId, device.Generation, device.Identity);
            var capabilities = await GetDirectMessageCapabilitiesAsync(context, token).ConfigureAwait(false);
            var files = sources.Select(file =>
                new DirectFileDescriptor(Guid.NewGuid(), Path.GetFileName(file.Name), file.Length)).ToArray();
            var batch = DirectFileBatch.Create(files, sources)
                        ?? throw new DirectMessageActionException(_getText("DirectMessagesFileUnavailable"));
            var key = DirectMessageFileTransferCoordinator.CreateTransferKey();
            transfer = CreateTransfer(peerId, device.InboxId, device.Generation, device.Identity, batch, key, false);
            var signal = new DirectMessageFileSignal(batch.Id, DirectMessageFileSignalKind.Offer, files,
                Convert.ToBase64String(key));
            var serialized = JsonSerializer.Serialize(signal, FileOfferJson.DirectMessageFileSignal);
            if (!FitsFileOffer(serialized))
                throw new DirectMessageActionException(_getText("DirectMessagesFileListTooLong"));
            if (!await RelayInvitationToOnlineDevicesAsync(context, peerId, batch.Id, DirectSignalAction.OfferFile,
                    serialized, token).ConfigureAwait(false))
            {
                var currentPeer = await ReadPeerAsync(context, peerId, token).ConfigureAwait(false);
                throw new DirectMessageActionException(_getText(currentPeer.Devices.Any(item => item.IsOnline)
                    ? "DirectMessagesFileUnavailable" : "DirectMessagesFilePeerOffline"));
            }

            _activeFile = transfer;
            TrackInvitation(batch.Id);
            PublishFile(transfer, DirectFileState.Waiting);
            transfer.RunSender(capabilities);
        }
        catch
        {
            if (transfer is null)
            {
                foreach (var stream in sources) await stream.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                if (ReferenceEquals(_activeFile, transfer)) _activeFile = null;
                transfer.Dispose();
            }
            throw;
        }
    }, token);

    public Task AcceptFilesAsync(Guid peerId, Guid id, string directory, int[] indices, CancellationToken token) =>
        ExclusiveAsync(async () =>
    {
        var transfer = RequireTransfer(peerId, id);
        if (!transfer.Incoming || _fileOverview?.State != DirectFileState.Offered) return;
        if (!transfer.Batch.CanAccept(indices))
            throw new DirectMessageActionException(_getText("DirectMessagesFileUnavailable"));
        var decision = await ReadInvitationNoticeAsync(id, token).ConfigureAwait(false);
        if (decision.State != DirectInvitationState.Ringing &&
            !(decision.State == DirectInvitationState.Accepted && decision.AcceptedInboxId == InboxId))
        {
            ApplyFileInvitationChanged(decision);
            throw new DirectMessageActionException(_getText("DirectMessagesFileUnavailable"));
        }
        var context = RequireContext();
        var route = transfer.GetPeerRoute();
        var pinnedPeer = RequirePinnedTarget(peerId, route.InboxId, route.Generation, route.Identity);
        var capabilities = await GetDirectMessageCapabilitiesAsync(context, token).ConfigureAwait(false);
        await transfer.RelayAcceptanceAsync(indices, async signal =>
        {
            if (await SendFileSignalAsync(context, pinnedPeer, id, DirectSignalAction.Accept, signal, token)
                    .ConfigureAwait(false)) return;
            ApplyFileInvitationChanged(await ReadInvitationNoticeAsync(id, token).ConfigureAwait(false));
            throw new DirectMessageActionException(_getText("DirectMessagesFileUnavailable"));
        }).ConfigureAwait(false);
        // Start the receiver immediately. The accepted-device notice also supplies the name if still in flight.
        transfer.AcceptedDeviceName = decision.AcceptedDeviceName ??
            _invitationChanges.GetValueOrDefault(id)?.AcceptedDeviceName;
        transfer.RunReceiver(capabilities, directory);
    }, token);

    public Task SkipFileAsync(Guid peerId, Guid id, int index, CancellationToken token) => ExclusiveAsync(async () =>
    {
        var transfer = RequireTransfer(peerId, id);
        if (_fileOverview?.State != DirectFileState.Transferring || !transfer.Batch.RequestSkip(index)) return;
        PublishFile(transfer, DirectFileState.Transferring);
        if (!transfer.Incoming) return;
        // Local discard is authoritative even if the optional early-stop notification arrives late.
        var route = transfer.GetPeerRoute();
        await SendFileSignalAsync(RequireContext(), RequirePinnedTarget(peerId, route.InboxId, route.Generation,
            route.Identity), id, DirectSignalAction.Signal,
            new DirectMessageFileSignal(id, DirectMessageFileSignalKind.SkipFile) { FileIndex = index }, token)
            .ConfigureAwait(false);
    }, token);

    public Task CancelFileAsync(Guid peerId, Guid id, bool reject, CancellationToken token) => ExclusiveAsync(async () =>
    {
        var transfer = RequireTransfer(peerId, id);
        transfer.Cancel(reject ? DirectFileState.Declined : DirectFileState.Cancelled);
        if (_context is { SessionToken: not null } context)
        {
            var route = transfer.GetPeerRoute();
            var signal = new DirectMessageFileSignal(id,
                reject ? DirectMessageFileSignalKind.Reject : DirectMessageFileSignalKind.Cancel);
            if (!reject && !transfer.Incoming)
            {
                await EndInvitationAsync(context, peerId, route.InboxId, id,
                    JsonSerializer.Serialize(signal, DirectMessageJsonContext.Default.DirectMessageFileSignal), token)
                    .ConfigureAwait(false);
                return;
            }
            if (!await SendFileSignalAsync(context,
                RequirePinnedTarget(peerId, route.InboxId, route.Generation, route.Identity), id,
                reject ? DirectSignalAction.Decline : DirectSignalAction.End,
                signal, token).ConfigureAwait(false))
                ApplyFileInvitationChanged(await ReadInvitationNoticeAsync(id, token).ConfigureAwait(false));
        }
    }, token);

    private Guid _signalRetryFrame;
    private DateTimeOffset _signalRetryAt;
    private DateTimeOffset _signalRetryUntil;
    private int _signalRetryAttempts;

    /// <summary>Checks whether the head signal can be processed without waiting for its retry.</summary>
    internal bool HasReadySignal() => _signals.Reader.TryPeek(out var notice) &&
        (_signalRetryFrame != notice.TransferId || _deliveryClock.GetUtcNow() >= _signalRetryAt);

    internal async Task ReceiveSignalsAsync(ServerContext context, CancellationToken token)
    {
        while (_signals.Reader.TryPeek(out var notice))
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_context, context)) return;
            if (notice.SenderUserId == _profileId || notice.TransferId == Guid.Empty || notice.Ciphertext.Length >
                DirectMessageLimits.MaxSignalCharacters)
            {
                _signals.Reader.TryRead(out _);
                continue;
            }

            var now = _deliveryClock.GetUtcNow();
            if (_signalRetryFrame != notice.TransferId)
            {
                _signalRetryFrame = notice.TransferId;
                _signalRetryAt = now;
                _signalRetryUntil = now.AddSeconds(60);
                _signalRetryAttempts = 0;
            }
            if (now < _signalRetryAt) return;
            if (_signalRetryAttempts > 0 && now >= _signalRetryUntil)
            {
                _signals.Reader.TryRead(out _);
                _signalRetryFrame = Guid.Empty;
                _signalRetryAt = default;
                _logger.Warning("Direct message signal directory retry expired for instance {InstanceId} and profile {ProfileId}",
                    _instanceId, _profileId);
                continue;
            }

            // The directory lookup is the only retryable step. Keep the head in place until
            // it succeeds, before decrypting or persisting any ratchet or invitation effects.
            var refreshed = false;
            if (notice.RecipientGeneration == _state.Generation && notice.SenderGeneration > 0 &&
                _state.Identity is not null && notice.SenderInboxId != Guid.Empty &&
                notice.SenderInboxId != _state.InboxId && notice.MessageType is 0 or 1 &&
                (notice.InvitationId != Guid.Empty || !_state.Conversations.TryGetValue(notice.SenderUserId, out var known) ||
                 known.PeerProfileKey is null || known.Blocked) &&
                (!_state.Conversations.TryGetValue(notice.SenderUserId, out var conversation) ||
                 conversation.PeerProfileKey is null || conversation.Blocked ||
                 !_directories.TryGetValue(notice.SenderUserId, out var directory) ||
                 !directory.Devices.Any(device => device.InboxId == notice.SenderInboxId &&
                     device.Identity == notice.SenderIdentity && device.Generation == notice.SenderGeneration)))
            {
                try
                {
                    await ReadPeerAsync(context, notice.SenderUserId, token).ConfigureAwait(false);
                    refreshed = true;
                }
                catch (Exception error) when (!token.IsCancellationRequested && IsTransientSignalFailure(error))
                {
                    _signalRetryAttempts++;
                    var delay = TimeSpan.FromSeconds(Math.Min(10, 1 << Math.Min(_signalRetryAttempts - 1, 3)));
                    if (error is AppApiException { RetryAfter: { } retryAfter } && retryAfter > delay) delay = retryAfter;
                    _signalRetryAt = delay >= _signalRetryUntil - now ? _signalRetryUntil : now + delay;
                    return;
                }
                catch (Exception error) when (!token.IsCancellationRequested &&
                    error is AppApiException or DirectMessageActionException)
                {
                    _signals.Reader.TryRead(out _);
                    _signalRetryFrame = Guid.Empty;
                    _signalRetryAt = default;
                    _logger.WriteSafeFailure(error, "DirectMessage.SignalDirectory", instanceId: _instanceId);
                    throw;
                }
            }
            if (!ReferenceEquals(_context, context)) return;
            if (!_signals.Reader.TryRead(out var current) || !ReferenceEquals(current, notice)) return;
            _signalRetryFrame = Guid.Empty;
            _signalRetryAt = default;
            var decoded = await DecryptAsync(context, notice.SenderUserId, notice.SenderIdentity, notice.SenderGeneration,
                notice.RecipientGeneration, notice.TransferId, notice.SessionId, notice.MessageType, notice.Ciphertext,
                notice.SenderInboxId, _profileId, token, notice.InvitationId, notice.Action, refreshed)
                .ConfigureAwait(false);
            if (decoded?.Frame.Signal is not { } serialized || decoded.Frame.Operation is not null ||
                decoded.Conversation.PendingIdentity is not null) continue;
            if (serialized.StartsWith(DirectCallSignal.Prefix, StringComparison.Ordinal))
            {
                await ReceiveCallSignalAsync(notice, decoded.Conversation, decoded.AccountState, serialized, token)
                    .ConfigureAwait(false);
                continue;
            }

            DirectMessageFileSignal? signal;
            try { signal = JsonSerializer.Deserialize(serialized, DirectMessageJsonContext.Default.DirectMessageFileSignal); }
            catch (JsonException) { continue; }
            if (signal is null || signal.TransferId != notice.InvitationId || !Enum.IsDefined(signal.Kind)) continue;
            var expectedAction = signal.Kind switch
            {
                DirectMessageFileSignalKind.Offer when signal.Description is null => DirectSignalAction.OfferFile,
                DirectMessageFileSignalKind.Accept => DirectSignalAction.Accept,
                DirectMessageFileSignalKind.Reject => DirectSignalAction.Decline,
                DirectMessageFileSignalKind.Cancel or DirectMessageFileSignalKind.Finished => DirectSignalAction.End,
                _ => DirectSignalAction.Signal
            };
            if (notice.Action != expectedAction) continue;
            var active = _activeFile;
            await SaveAsync(WithDecodedAccount(SetConversation(_state, decoded.Conversation), decoded.AccountState),
                token).ConfigureAwait(false);
            if (active is null && notice.Action == DirectSignalAction.OfferFile)
            {
                await ReceiveFileOfferAsync(notice, signal, token).ConfigureAwait(false);
                continue;
            }

            if (notice.Action == DirectSignalAction.Accept &&
                !await SelectRespondingDeviceAsync(notice, token).ConfigureAwait(false)) continue;
            if (signal.Kind != DirectMessageFileSignalKind.Finished &&
                active is not null && active.Id == signal.TransferId && active.PeerId == notice.SenderUserId &&
                active.GetPeerRoute() is var activeRoute && activeRoute.Generation == notice.SenderGeneration &&
                activeRoute.InboxId == notice.SenderInboxId && activeRoute.Identity == notice.SenderIdentity &&
                notice.Action is DirectSignalAction.Signal or DirectSignalAction.Accept or DirectSignalAction.Decline or DirectSignalAction.End)
                active.Handle(signal);
        }
    }

    internal static bool IsTransientSignalFailure(Exception error) => error switch
    {
        AppApiException api => api.TrustChange is null && (api.Code is AppApiError.Unreachable or AppApiError.Timeout ||
                               api.IsRateLimited || api.StatusCode is >= 500),
        Microsoft.AspNetCore.SignalR.HubException hub => SignalRCommandErrors.ToApplicationException(hub).ServerCode is
            ApiErrorCodes.RateLimited or ApiErrorCodes.InternalError,
        // The caller checks its own token. A transport may cancel an invocation independently on disconnect.
        OperationCanceledException or IOException or TimeoutException or HttpRequestException or
            System.Net.WebSockets.WebSocketException => true,
        _ => false
    };

    internal async Task ReceiveFileOfferAsync(DirectMessageSignalNotice notice, DirectMessageFileSignal signal,
        CancellationToken token)
    {
        // The relay will not replay the offer. Keep the transient route only until the server decides.
        if (!TrackInvitation(notice.InvitationId, file: new PendingFileOffer(notice, signal))) return;
        var decision = await ReadInvitationNoticeAsync(notice.InvitationId, token).ConfigureAwait(false);
        await ApplyDecisionAsync(decision, token).ConfigureAwait(false);
    }

    private async Task<bool> ShowFileOfferAsync(PendingFileOffer offer, CancellationToken token)
    {
        if (_activeFile is not null || _state.Conversations.GetValueOrDefault(offer.Route.SenderUserId) is not { } dialog ||
            CreateIncomingOffer(offer.Route, dialog, offer.Signal) is not { } incoming) return false;
        try
        {
            if (dialog.IsDeleted)
                await SaveAsync(SetConversation(_state, dialog with { IsDeleted = false }), token).ConfigureAwait(false);
            lock (_contextGate)
            {
                if (_context?.SessionToken is null || _invitationChanges.TryGetValue(incoming.Id, out var newer) &&
                    newer.State != DirectInvitationState.Ringing) return false;
                _activeFile = incoming;
            }
            PublishFile(incoming, DirectFileState.Offered);
            incoming.ExpireOffer();
            return true;
        }
        finally
        {
            if (!ReferenceEquals(_activeFile, incoming)) incoming.Dispose();
        }
    }

    private DirectFileTransfer? CreateIncomingOffer(DirectMessageSignalNotice notice, DirectConversation conversation,
        DirectMessageFileSignal signal)
    {
        if (signal is not
            {
                Kind: DirectMessageFileSignalKind.Offer, Description: null, Files: { } files,
                TransferKey: { Length: 44 } encoded
            })
            return null;
        if (_activationRequired || _state.NeedsActivation || conversation.Blocked ||
            conversation.PendingIdentity is not null || _state.Generation != notice.RecipientGeneration ||
            conversation.PeerProfileKey is not { } profileKey ||
            !_directories.TryGetValue(notice.SenderUserId, out var directory) || directory.IsBlocked ||
            !directory.Devices.Any(device => device.InboxId == notice.SenderInboxId &&
                device.Generation == notice.SenderGeneration && device.ProfilePublicKey == profileKey &&
                device.Identity == notice.SenderIdentity) ||
            notice.SenderGeneration < 1) return null;

        var batch = DirectFileBatch.Create(files);
        if (batch is null || batch.Id != signal.TransferId) return null;
        var ids = files.Select(item => item.Id).ToHashSet();
        if (conversation.Files?.Any(item => ids.Contains(item.TransferId)) == true ||
            conversation.ClearedMessageIds?.Any(ids.Contains) == true) return null;

        var key = new byte[32];
        if (Convert.TryFromBase64String(encoded, key, out var bytes) && bytes == key.Length)
            return CreateTransfer(notice.SenderUserId, notice.SenderInboxId, notice.SenderGeneration, notice.SenderIdentity,
                batch, key, true);
        CryptographicOperations.ZeroMemory(key);
        return null;
    }

    private DirectFileTransfer CreateTransfer(Guid peerId, Guid peerInboxId, long peerGeneration,
        DirectMessagePublicIdentity peerIdentity, DirectFileBatch batch, byte[] key, bool incoming)
    {
        DirectFileTransfer? transfer = null;
        transfer = new DirectFileTransfer(peerId, peerInboxId, peerGeneration, peerIdentity, batch, key,
            incoming, (signal, token) => SendTransferSignalAsync(transfer!, signal, token),
            token => RenewPeerLeaseAsync(transfer!, token), PublishFile,
            CompleteFileAsync, _lifetime, RequireContext().ServerAddress);
        return transfer;
    }

    private Task SendTransferSignalAsync(DirectFileTransfer transfer, DirectMessageFileSignal signal,
        CancellationToken token)
    {
        RelayDirectMessageSignalRequest? request = null;
        var route = transfer.GetPeerRoute();
        return RelayFileNegotiationAsync(TryRelayAsync, token);

        async Task<bool> TryRelayAsync(CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var context = RequireContext();
                var hub = _hub;
                if (hub is { IsConnected: true } && hub.UsesSessionToken(context.SessionToken))
                {
                    if (!ReferenceEquals(_activeFile, transfer) || route != transfer.GetPeerRoute() ||
                        request is not null && request.InboxId != _state.InboxId)
                        throw new IOException("Direct transfer authorization was lost.");
                    var peer = RequirePinnedTarget(transfer.PeerId, route.InboxId,
                        route.Generation, route.Identity);
                    try
                    {
                        request ??= await PrepareSignalAsync(context, peer, Guid.NewGuid(), transfer.Id,
                            DirectSignalAction.Signal, JsonSerializer.Serialize(signal,
                                DirectMessageJsonContext.Default.DirectMessageFileSignal), cancellationToken)
                            .ConfigureAwait(false);
                        if (ReferenceEquals(_hub, hub) && ReferenceEquals(_context, context) &&
                            hub.UsesSessionToken(context.SessionToken) &&
                            await hub.RelayAsync(request, cancellationToken).ConfigureAwait(false)) return true;
                    }
                    catch (Exception exception) when (exception is HubException or InvalidOperationException &&
                                                       (!hub.IsConnected || !hub.UsesSessionToken(_context?.SessionToken)))
                    { }
                    if (hub.IsConnected && hub.UsesSessionToken(_context?.SessionToken))
                        throw new IOException("Direct transfer authorization was lost.");
                }
                Wake();
                return false;
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    /// <summary>Waits outside the inbox gate and retries one explicitly rejected negotiation frame.</summary>
    internal static async Task RelayFileNegotiationAsync(Func<CancellationToken, Task<bool>> tryRelay,
        CancellationToken token)
    {
        var retried = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (await tryRelay(token).ConfigureAwait(false)) return;
            }
            catch (HubException error) when (!retried && SignalRCommandErrors.ToApplicationException(error) is
            { ServerCode: ApiErrorCodes.RateLimited, RetryAfter: { } delay } && delay <= TimeSpan.FromSeconds(5))
            {
                retried = true;
                await Task.Delay(ApiRetryDelay.WithJitter(TimeSpan.FromSeconds(1), delay), token).ConfigureAwait(false);
                continue;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), token).ConfigureAwait(false);
        }
    }

    private Task<bool> SendFileSignalAsync(ServerContext context, DirectTarget peer, Guid invitationId,
        DirectSignalAction action, DirectMessageFileSignal signal, CancellationToken token) =>
        RelaySignalAsync(context, peer, Guid.NewGuid(), invitationId, action,
            JsonSerializer.Serialize(signal, DirectMessageJsonContext.Default.DirectMessageFileSignal), token);

    private async Task<bool> RenewPeerLeaseAsync(DirectFileTransfer transfer, CancellationToken token)
    {
        var state = _publishedState;
        if (_context is not { SessionToken: not null } || _activationRequired || state.NeedsActivation ||
            state.Conversations.GetValueOrDefault(transfer.PeerId) is not { PendingIdentity: null, Blocked: false }) return false;
        if (_hub is not { IsConnected: true } hub) throw new IOException("The direct-message watcher is reconnecting.");
        try
        {
            var route = transfer.GetPeerRoute();
            return await hub.RenewPeerLeaseAsync(new DirectMessagePeerLeaseRequest(state.InboxId, transfer.PeerId,
                route.Generation, route.InboxId, transfer.Id), token).ConfigureAwait(false);
        }
        catch (InvalidOperationException exception) when (!ReferenceEquals(_hub, hub) || !hub.IsConnected)
        {
            throw new IOException("The direct-message watcher was replaced during renewal.", exception);
        }
        catch (HubException exception)
        {
            var error = SignalRCommandErrors.ToApplicationException(exception);
            return error.ServerCode is ApiErrorCodes.SessionExpired or ApiErrorCodes.RateLimited
                ? throw new IOException("The direct-message watcher could not renew the lease yet.", exception)
                : false;
        }
    }

    private async Task<DirectMessageCapabilityDto> GetDirectMessageCapabilitiesAsync(ServerContext context,
        CancellationToken token)
    {
        var capabilities = await _api.DirectMessageCapabilitiesAsync(context, token).ConfigureAwait(false);
        var hasStun = Uri.TryCreate(capabilities.StunUrl, UriKind.Absolute, out var stun) && stun.Scheme == "stun";
        var turn = capabilities.TurnServer;
        var hasTurn = turn is
        {
            Urls.Count: > 0,
            Username.Length: > 0,
            Credential.Length: > 0,
            RelayPortMin: >= 1 and <= 65535 and var minPort,
            RelayPortMax: >= 1 and <= 65535 and var maxPort
        } && minPort <= maxPort;
        if (!hasStun && !hasTurn)
            throw new DirectMessageActionException("Сервер переписки не предоставил корректные параметры ICE.");
        return capabilities with
        {
            StunUrl = hasStun ? stun!.AbsoluteUri : null,
            TurnServer = hasTurn ? turn : null
        };
    }

    private DirectFileTransfer RequireTransfer(Guid peerId, Guid id) =>
        _activeFile is { } transfer && transfer.PeerId == peerId && transfer.Id == id ? transfer :
            throw new DirectMessageActionException("Предложение файла больше не доступно.");

    private void PublishFile(DirectFileTransfer transfer, DirectFileState state)
    {
        var key = Key(transfer.PeerId);
        lock (_transferPublication)
        {
            if (!ReferenceEquals(_activeFile, transfer)) return;
            _fileOverview = transfer.Batch.Snapshot(key, transfer.Incoming, state);
        }
        _transferChanged(key);
    }

    private void ForgetFileTransfer(Guid peerId)
    {
        foreach (var (id, tracked) in _invitations)
            if (tracked.File?.Route.SenderUserId == peerId) ForgetInvitation(id);
        DirectFileTransfer? cancelled = null;
        lock (_transferPublication)
        {
            if (_activeFile is { } active && active.PeerId == peerId)
            {
                cancelled = active;
                _activeFile = null;
            }
            if (_fileOverview?.Conversation.PeerId == peerId) _fileOverview = null;
        }
        cancelled?.Cancel();
    }

    private async Task ReleaseFileInvitationAsync(DirectFileTransfer transfer, DirectFileState state)
    {
        // The sender completes only after the receiver has committed the file and returned its verified receipt.
        // A receiving device must not interrupt that receipt by ending the lease first.
        if (transfer.AcceptedElsewhere || state == DirectFileState.Completed && transfer.Incoming ||
            state is DirectFileState.Declined or DirectFileState.Cancelled or DirectFileState.AccessLost ||
            _context is not { SessionToken: not null } context ||
            !_invitations.ContainsKey(transfer.Id)) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var signal = new DirectMessageFileSignal(transfer.Id,
                state == DirectFileState.Completed ? DirectMessageFileSignalKind.Finished : DirectMessageFileSignalKind.Cancel);
            await EndInvitationAsync(context, transfer.PeerId, transfer.GetPeerRoute().InboxId, transfer.Id,
                JsonSerializer.Serialize(signal, DirectMessageJsonContext.Default.DirectMessageFileSignal), deadline.Token)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Loss of the signaling route cannot roll back a completed download. The server will expire its lease.
        }
    }

    private Task CompleteFileAsync(DirectFileTransfer transfer, DirectFileState state) =>
        ExclusiveAsync(async () =>
        {
            if (!ReferenceEquals(_activeFile, transfer)) return;
            try
            {
                if (!transfer.AcceptedElsewhere)
                {
                    var conversation = RequireConversation(transfer.PeerId);
                    var items = transfer.Batch.Results(transfer.Incoming, state, transfer.AcceptedDeviceName);
                    var ids = items.Select(item => item.TransferId).ToHashSet();
                    var others = (conversation.Files ?? []).Where(file => !ids.Contains(file.TransferId));
                    await SaveAsync(SetConversation(_state, conversation with { Files = [.. others, .. items] }),
                            _lifetime).ConfigureAwait(false);
                    RequestHistorySync();
                    await ReleaseFileInvitationAsync(transfer, state).ConfigureAwait(false);
                }
            }
            finally
            {
                ForgetInvitation(transfer.Id);
                if (transfer.AcceptedElsewhere)
                {
                    lock (_transferPublication) _fileOverview = null;
                    _transferChanged(Key(transfer.PeerId));
                }
                else PublishFile(transfer, state);
                _activeFile = null;
            }
        }, _lifetime);
}
