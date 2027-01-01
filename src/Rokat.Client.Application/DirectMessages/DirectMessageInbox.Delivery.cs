using System.Text.Json;
using System.Threading.Channels;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.DirectMessages;
using Rokat.Client.Core.Transport;
using Serilog.Events;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Commits authenticated history and ratchet transitions before acknowledging a delivery.</summary>
internal sealed partial class DirectMessageInbox
{
    private const int SendSessionLifetimeDays = 7;

    private static readonly TimeSpan SendSessionLifetime = TimeSpan.FromDays(SendSessionLifetimeDays);

    // Keep a receive ratchet through the send window, local retry window, and relay TTL, with one day for clock skew.
    private static readonly TimeSpan SessionRetention =
        TimeSpan.FromDays(SendSessionLifetimeDays + RetentionDays * 2 + 1);

    private const int MaximumMessagesPerSendSession = 32;
    private const int IncomingBatchSize = 8;
    private readonly Channel<DirectMessageSignalNotice> _signals = CreateSignalQueue();

    internal static Channel<DirectMessageSignalNotice> CreateSignalQueue() =>
        Channel.CreateBounded<DirectMessageSignalNotice>(new BoundedChannelOptions(256)
        {
            SingleReader = false,
            FullMode = BoundedChannelFullMode.Wait
        });
    private IReadOnlyList<DirectOutgoing>? _scannedOutbox;
    private DirectOutgoing[] _waitingOutbox = [];
    private DirectOutgoing[] _monitoredOutbox = [];
    private Guid _lastWaiting;
    private Guid _lastReceipt;
    private readonly Dictionary<Guid, DateTimeOffset> _deliveryRetryAfter = [];
    // The server budgets pending reads, acknowledgements and receipt lookups together.
    private DateTimeOffset _queryRetryAfter;
    private DateTimeOffset _inboxRetryAfter;
    private bool _deliveryWasSkipped;

    public Task SendAsync(Guid peerId, DirectOperationKind kind, Guid messageId, string value, bool reactionPresent,
        CancellationToken token, Guid? replyToMessageId = null) =>
        SendCoreAsync(peerId, kind, messageId, value, reactionPresent, replyToMessageId, fromNotification: false, token);

    public Task ToggleReactionAsync(Guid peerId, Guid messageId, string emoji, CancellationToken token) =>
        SendCoreAsync(peerId, DirectOperationKind.Reaction, messageId, emoji, reactionPresent: null,
            replyToMessageId: null, fromNotification: false, token);

    internal Task ReplyToNotificationAsync(Guid peerId, Guid messageId, string text, CancellationToken token) =>
        SendCoreAsync(peerId, DirectOperationKind.Message, Guid.Empty, text.Trim(), true, messageId,
            fromNotification: true, token);

    private Task SendCoreAsync(Guid peerId, DirectOperationKind kind, Guid messageId, string value, bool? reactionPresent,
        Guid? replyToMessageId, bool fromNotification, CancellationToken token) => ExclusiveAsync(async () =>
    {
        if (RequireConversation(peerId).IsDeleted) throw new DirectMessageActionException("Диалог недоступен.");
        var context = RequireContext();
        await EnsureKeysAsync(context, token).ConfigureAwait(false);
        var conversation = RequireConversation(peerId);
        if (kind == DirectOperationKind.Message)
        {
            if (replyToMessageId is { } replyId && (fromNotification
                    ? GetNotificationSource(_state, peerId, replyId, requireUnread: false) is null
                    : !Messages(peerId, string.Empty).Any(message => message.Id == replyId && !message.IsMissedCall)))
                throw new DirectMessageActionException("Сообщение для ответа недоступно.");
            messageId = Guid.NewGuid();
        }
        else if (kind is DirectOperationKind.Read or DirectOperationKind.MissedCall ||
                 !Messages(peerId, string.Empty).Any(message => message.Id == messageId &&
                     !message.IsMissedCall && (message.IsOwn || kind == DirectOperationKind.Reaction)))
            throw new DirectMessageActionException("Сообщение недоступно для изменения.");
        var logicalTime = NextLogicalTime(conversation);
        var created = DirectConversationHistory.CreationTime(conversation, _state.Outbox, _profileId,
            logicalTime, NextOperationUtc());
        // Resolve toggles inside the inbox gate so a second click sees the first durable intent.
        var present = reactionPresent ?? DirectConversationHistory.NextReactionPresent(conversation,
            _state.Outbox, _profileId, messageId, value);
        var operation = new DirectOperation(Guid.NewGuid(), kind, messageId, _profileId, value, created,
            present, logicalTime, replyToMessageId);
        if (!DirectConversationHistory.IsValid(operation, _profileId))
            throw new DirectMessageActionException(
                $"Сообщение должно содержать до {DirectConversationHistory.MaximumTextLength} символов.");
        var (cipher, next) = await PrepareDeliveryAsync(context, peerId, operation, token).ConfigureAwait(false);
        var outgoing = new DirectOutgoing(peerId, operation, cipher, DateTimeOffset.UtcNow,
            ExpectedPeerKey: next.PeerProfileKey);
        await SaveAsync(StageOutgoing(next, outgoing, fromNotification), token).ConfigureAwait(false);
        if (fromNotification) RequestHistorySync();
        Wake();
    }, token);

    private long NextLogicalTime(DirectConversation conversation) =>
        DirectConversationHistory.AdvanceLogicalTime(conversation.Operations.Select(operation => operation.LogicalTime)
            .Concat(_state.Outbox.Where(item => item.PeerId == conversation.PeerId &&
                item.Status == DirectMessageDeliveryStatus.Unknown).Select(item => item.Operation.LogicalTime))
            .DefaultIfEmpty().Max());

    internal DirectInboxState StageOutgoing(DirectConversation conversation, DirectOutgoing outgoing,
        bool fromNotification)
    {
        var operation = outgoing.Operation;
        // Never redact the original or publish a change to sibling devices before server admission.
        if (operation.Kind == DirectOperationKind.Message)
            conversation = DirectConversationHistory.Apply(conversation, operation, false);
        var state = _state with { Outbox = [.. _state.Outbox, outgoing] };
        // A notification reply, its read boundary and any receipt intents share one durable write.
        return fromNotification
            ? MarkRead(state, conversation, DirectConversationHistory.UnreadThrough(conversation,
                operation.ReplyToMessageId ?? throw new InvalidOperationException()))
            : SetConversation(state, conversation);
    }

    private async Task<(SendDirectMessageRequest Request, DirectConversation Conversation)> PrepareDeliveryAsync(
        ServerContext context, Guid peerId, DirectOperation operation, CancellationToken token)
    {
        var envelopeId = Guid.NewGuid();
        for (var attempt = 0; ; attempt++)
        {
            var peer = await ReadPeerAsync(context, peerId, token).ConfigureAwait(false);
            try
            {
                return await EncryptDeliveryAsync(context, RequireConversation(peerId), peer, envelopeId,
                    operation, token).ConfigureAwait(false);
            }
            catch (AppApiException conflict) when (conflict.StatusCode == 409 && attempt < 2)
            {
                // A pre-key changed during encryption. No ratchet or copy is committed until the roster is complete.
                token.ThrowIfCancellationRequested();
            }
        }
    }

    internal static DirectOutgoing[] RedactOutgoing(IReadOnlyList<DirectOutgoing> outbox, Guid peerId, Guid messageId) =>
        [.. outbox.Select(item => item.PeerId == peerId && item.Operation.MessageId == messageId &&
            item.Operation.Kind is DirectOperationKind.Message or DirectOperationKind.Edit
            ? item with
            {
                Operation = item.Operation with { Value = string.Empty },
                Request = item.Request with { Copies = [] },
                Status = item.Status == DirectMessageDeliveryStatus.Unknown
                    ? DirectMessageDeliveryStatus.Rejected : item.Status
            }
            : item)];

    private async Task<(SendDirectMessageRequest Request, DirectConversation Conversation)> EncryptDeliveryAsync(
        ServerContext context, DirectConversation conversation, DirectMessagePeerDto peer, Guid frameId,
        DirectOperation operation, CancellationToken token, SendDirectMessageRequest? retry = null)
    {
        if (peer.IsBlocked) throw new DirectMessageActionException("Снимите блокировку, чтобы отправить сообщение.");
        if (peer.Devices.Count == 0) throw new DirectMessageActionException("У собеседника ещё нет ключей переписки.");
        var own = await ReadOwnDevicesAsync(context, token).ConfigureAwait(false);
        var targets = peer.Devices.Select(item => new DirectTarget(peer.UserId, peer.DisplayName, item))
            .Concat(own.Devices.Where(item => item.InboxId != _state.InboxId)
                .Select(item => new DirectTarget(_profileId, own.DisplayName, item))).ToArray();
        if (targets.Length > DirectMessageLimits.MaxCopies)
            throw new DirectMessageActionException("Превышено число устройств для защищённой доставки.");
        var copies = new List<DirectMessageCopy>(targets.Length);
        foreach (var target in targets)
        {
            var existing = retry?.Copies.SingleOrDefault(copy =>
                copy.RecipientInboxId == target.InboxId && copy.RecipientGeneration == target.Generation);
            if (existing is not null)
            {
                copies.Add(existing);
                continue;
            }
            var result = await EncryptAsync(context, conversation, target, frameId, operation, null, token)
                .ConfigureAwait(false);
            copies.Add(result.Request);
            conversation = result.Conversation;
        }
        return (new SendDirectMessageRequest(_state.InboxId, peer.UserId, frameId, copies), conversation);
    }

    private async Task<(DirectMessageCopy Request, DirectConversation Conversation)> EncryptAsync(
        ServerContext context, DirectConversation conversation, DirectTarget peer, Guid frameId,
        DirectOperation? operation, string? signal, CancellationToken token, Guid invitationId = default,
        DirectSignalAction action = DirectSignalAction.Signal)
    {
        var expected = peer.UserId == _profileId ? _state.ProfilePublicKey : conversation.PeerProfileKey;
        if (conversation.PendingIdentity is not null || expected is null || expected != peer.Device.ProfilePublicKey)
            throw new DirectMessageActionException("Ключ собеседника изменился. Сверьте эмодзи перед отправкой.");
        if (conversation.Blocked) throw new DirectMessageActionException("Снимите блокировку, чтобы отправить сообщение.");
        var proof = DirectDeviceIdentity.Sign(context, _state.InboxId, _state.Identity!);
        var json = action == DirectSignalAction.OfferFile ? FileOfferJson : DirectMessageJsonContext.Default;
        var plaintext = JsonSerializer.Serialize(new DirectPlaintext(1, _instanceId, _profileId, peer.UserId,
                _state.Generation, peer.Generation, _state.Identity!, peer.Identity, frameId, operation, signal,
                _state.InboxId, peer.InboxId, conversation.PeerId, context.DeviceId, proof.PublicKey, proof.Signature,
                invitationId, action), json.DirectPlaintext);
        var now = DateTimeOffset.UtcNow;
        var sessions = RetainSessions(conversation, now);
        var session = sessions.Where(pair => pair.Value is
        {
            PeerInboxId: var inboxId, LocalGeneration: var localGeneration,
            PeerGeneration: var peerGeneration, MessagesSent: < MaximumMessagesPerSendSession,
            CreatedUtc: { } created
        } && inboxId == peer.InboxId && localGeneration == _state.Generation &&
            peerGeneration == peer.Generation && created >= now - SendSessionLifetime)
            .OrderByDescending(pair => pair.Value.CreatedUtc).FirstOrDefault();
        DirectMessageCryptoResult<EncryptedDirectMessage> result;
        if (session.Value is null)
        {
            var bundle = await _api.DirectMessageClaimAsync(context, peer.UserId,
                new ClaimDirectMessagePreKeyRequest(_state.InboxId, peer.Generation, Guid.NewGuid(), peer.InboxId), token)
                .ConfigureAwait(false);
            if (bundle.Generation != peer.Generation || bundle.Identity != peer.Identity)
                throw new DirectMessageActionException("Ключ собеседника изменился. Обновите диалог.");
            result = DirectMessageCrypto.CreateOutboundSession(_state.AccountState!, bundle.Identity, bundle.PreKey,
                bundle.IsFallback, plaintext);
        }
        else result = DirectMessageCrypto.Encrypt(session.Value.State, plaintext);

        var encrypted = result.Value ?? throw new DirectMessageActionException("Не удалось зашифровать сообщение.");
        var lengthLimit = signal is null
            ? DirectMessageLimits.MaxEnvelopeCharacters
            : DirectMessageLimits.MaxSignalCharacters;
        if (encrypted.Ciphertext.Length > lengthLimit)
            throw new DirectMessageActionException("Зашифрованное сообщение превышает допустимый размер.");
        sessions[encrypted.SessionId] = session.Value is null
            ? new DirectPeerSession(encrypted.SessionState, _state.Generation, peer.Generation, 1, now, now, peer.InboxId)
            : session.Value with
            {
                State = encrypted.SessionState,
                MessagesSent = session.Value.MessagesSent + 1,
                LastUsedUtc = now
            };
        return (new DirectMessageCopy(peer.InboxId, peer.Generation, encrypted.SessionId, encrypted.MessageType,
            encrypted.Ciphertext), conversation with { Sessions = sessions });
    }

    private async Task ReceivePendingAsync(ServerContext context, CancellationToken token)
    {
        var snapshot = _publishedState;
        bool IsCurrent() => ReferenceEquals(context, _context) && context.SessionToken is not null &&
            _publishedState.Generation == snapshot.Generation && _publishedState.InboxId == snapshot.InboxId &&
            !_activationRequired && !_publishedState.NeedsActivation;

        if (_deliveryClock.GetUtcNow() < InboxRetryAfter())
        {
            ScheduleHistoryInboxRetry();
            return;
        }
        long after = 0;
        var skipped = 0;
        var acknowledged = 0;
        HashSet<Guid>? unavailablePeers = null;
        for (var count = 0; count < 10; count++)
        {
            if (!IsCurrent()) return;
            await DrainSignalsAsync().ConfigureAwait(false);
            if (!IsCurrent()) return;
            _syncStage = "ReceivePending";
            DirectMessagePageDto page;
            try
            {
                page = await _api.DirectMessagePendingAsync(context, snapshot.InboxId, after, token)
                    .ConfigureAwait(false);
            }
            catch (AppApiException exception) when (!token.IsCancellationRequested &&
                (exception.IsRateLimited || IsTemporaryDeliveryFailure(exception)))
            {
                DeferInbox(exception);
                return;
            }
            catch (AppApiException exception) when (exception.StatusCode == 409)
            {
                await HandleConflictAsync().ConfigureAwait(false);
                throw;
            }

            var acknowledgements = new List<DirectMessageEnvelopeDto>(page.Items.Count);
            var index = 0;
            while (index < page.Items.Count)
            {
                await DrainSignalsAsync().ConfigureAwait(false);
                if (!IsCurrent()) return;
                await ExclusiveAsync(ApplyBatchAsync, token).ConfigureAwait(false);
            }
            await DrainSignalsAsync().ConfigureAwait(false);
            if (!IsCurrent()) return;
            _syncStage = "Acknowledge";
            if (!await AcknowledgePageAsync(acknowledgements).ConfigureAwait(false)) return;
            acknowledged += acknowledgements.Count;
            if (page.Items.Count < DirectMessageLimits.MaxPageSize)
            {
                _historyDelivery.CompleteInboxCheck();
                break;
            }

            async Task ApplyBatchAsync()
            {
                if (!IsCurrent()) return;
                var original = _state;
                _batchOriginal = original;
                _batchDirty = false;
                _batchArrivals.Clear();
                try
                {
                    var refreshHistory = false;
                    var end = Math.Min(index + IncomingBatchSize, page.Items.Count);
                    do
                    {
                        var envelope = page.Items[index++];
                        if (envelope is null || envelope.Sequence <= after)
                            throw new AppApiException(AppApiError.InvalidResponse);
                        after = envelope.Sequence;
                        var accepted = _state.Accepted;
                        if (await AcceptUnlessUnavailableAsync(envelope).ConfigureAwait(false))
                        {
                            acknowledgements.Add(envelope);
                            if (!ReferenceEquals(accepted, _state.Accepted) && _historyDelivery.CoversIncoming(after))
                                refreshHistory = true;
                        }
                        else
                        {
                            _historyDelivery.DeferEnvelope(after);
                            skipped++;
                        }
                    } while (index < end && IsCurrent() && !SignalsWaiting());

                    if (_batchDirty) _syncStage = "PersistIncoming";
                    await CommitBatchAsync(token).ConfigureAwait(false);
                    if (refreshHistory) RequestHistorySync();
                }
                catch
                {
                    _state = original;
                    _batchOriginal = null;
                    _batchDirty = false;
                    _batchArrivals.Clear();
                    throw;
                }
            }
        }

        if ((skipped > 0) != _deliveryWasSkipped)
        {
            var state = skipped > 0 ? "Delayed" : "Resumed";
            _logger.Write(skipped > 0 ? LogEventLevel.Warning : LogEventLevel.Information,
                SafeClientLog.DirectMessageDeliveryTemplate, state, acknowledged, skipped, _instanceId, _profileId);
        }

        _deliveryWasSkipped = skipped > 0;

        async Task<bool> AcceptUnlessUnavailableAsync(DirectMessageEnvelopeDto envelope)
        {
            var peer = envelope.SenderUserId == _profileId ? envelope.ConversationUserId : envelope.SenderUserId;
            if (unavailablePeers?.Contains(peer) == true) return false;
            try
            {
                return await TryAcceptEnvelopeAsync(context, envelope, token).ConfigureAwait(false);
            }
            catch (AppApiException exception) when (!token.IsCancellationRequested && IsTemporaryDeliveryFailure(exception))
            {
                // A directory lookup may fail for every copy from this peer. Leave them pending for the next pass.
                (unavailablePeers ??= []).Add(peer);
                if (unavailablePeers.Count == 1)
                    _logger.WriteSafeFailure(exception, "DirectMessage.Sync.ApplyEnvelope", instanceId: _instanceId);
                return false;
            }
        }

        // Only a committed page can be acknowledged. Network waits never own the inbox gate.
        async Task<bool> AcknowledgePageAsync(List<DirectMessageEnvelopeDto> page)
        {
            foreach (var envelope in page)
            {
                if (!IsCurrent()) return false;
                await DrainSignalsAsync().ConfigureAwait(false);
                if (!IsCurrent()) return false;
                try
                {
                    await _api.DirectMessageAcknowledgeAsync(context, envelope.SenderUserId, envelope.EnvelopeId,
                        new DirectMessageInboxRequest(snapshot.InboxId), token).ConfigureAwait(false);
                }
                catch (AppApiException exception) when (!token.IsCancellationRequested &&
                    (exception.IsRateLimited || IsTemporaryDeliveryFailure(exception)))
                {
                    // The accepted set is durable even when only part of the page was acknowledged.
                    DeferInbox(exception);
                    return false;
                }
                catch (AppApiException exception) when (exception.StatusCode == 409)
                {
                    await HandleConflictAsync().ConfigureAwait(false);
                    throw;
                }
            }
            return true;
        }

        DateTimeOffset InboxRetryAfter() =>
            _inboxRetryAfter > _queryRetryAfter ? _inboxRetryAfter : _queryRetryAfter;

        void DeferInbox(AppApiException failure)
        {
            if (!IsCurrent()) return;
            if (failure.IsRateLimited) _queryRetryAfter = DeliveryRetryAfter(failure);
            else
            {
                _inboxRetryAfter = DeliveryRetryAfter(failure);
                _logger.WriteSafeFailure(failure, $"DirectMessage.Sync.{_syncStage}", instanceId: _instanceId);
            }
            ScheduleHistoryInboxRetry();
        }

        void ScheduleHistoryInboxRetry()
        {
            if (!_historyDelivery.AwaitingInbox) return;
            var wait = (InboxRetryAfter() - _deliveryClock.GetUtcNow()).TotalMilliseconds;
            _nextDelivery = Math.Min(_nextDelivery,
                Environment.TickCount64 + (long)Math.Clamp(Math.Ceiling(wait), 10, 20_000));
        }

        bool SignalsWaiting() => HasReadySignal() || !_invitationChanges.IsEmpty ||
            !_invitations.IsEmpty && Environment.TickCount64 >= _nextInvitationCheck;

        Task DrainSignalsAsync() => !SignalsWaiting() ? Task.CompletedTask : ExclusiveAsync(async () =>
        {
            if (!IsCurrent()) return;
            await ReceiveInvitationChangesAsync(false, token).ConfigureAwait(false);
            await ReceiveSignalsAsync(context, token).ConfigureAwait(false);
        }, token);

        Task HandleConflictAsync() => ExclusiveAsync(() =>
        {
            if (IsCurrent()) RequireActivationForLocalInboxConflict();
            return Task.CompletedTask;
        }, token);
    }

    private async Task<bool> TryAcceptEnvelopeAsync(ServerContext context, DirectMessageEnvelopeDto envelope,
        CancellationToken token)
    {
        if (envelope.RecipientGeneration != _state.Generation ||
            envelope.SenderUserId == Guid.Empty || envelope.SenderInboxId == Guid.Empty ||
            envelope.SenderInboxId == _state.InboxId || envelope.ConversationUserId == Guid.Empty ||
            envelope.SenderUserId == envelope.ConversationUserId ||
            (envelope.SenderUserId != _profileId && envelope.ConversationUserId != _profileId) ||
            envelope.SenderIdentity is null || string.IsNullOrEmpty(envelope.SessionId) ||
            envelope.EnvelopeId == Guid.Empty ||
            envelope.Ciphertext is not { Length: > 0 and <= DirectMessageLimits.MaxEnvelopeCharacters })
            return false;

        _syncStage = "ApplyEnvelope";
        try
        {
            return _state.Accepted.Any(item =>
                       item.SenderId == envelope.SenderUserId && item.EnvelopeId == envelope.EnvelopeId) ||
                   await ApplyEnvelopeAsync(context, envelope, token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is DirectMessageActionException or DirectMessageCryptoException
            or System.Security.Cryptography.CryptographicException or JsonException or
            AppApiException { StatusCode: 403 or 404 } or AppApiException { Code: AppApiError.InvalidResponse })
        {
            // Keep the affected copy unacknowledged, but allow independent dialogs to commit.
            return false;
        }
    }

    private void RequireActivationForLocalInboxConflict()
    {
        _activationRequired = true;
        _changed();
    }

    private async Task<bool> ApplyEnvelopeAsync(ServerContext context, DirectMessageEnvelopeDto envelope,
        CancellationToken token)
    {
        var own = envelope.SenderUserId == _profileId;
        var peerId = own ? envelope.ConversationUserId : envelope.SenderUserId;
        var decoded = await DecryptAsync(context, envelope.SenderUserId, envelope.SenderIdentity,
            envelope.SenderGeneration, envelope.RecipientGeneration, envelope.EnvelopeId, envelope.SessionId,
            envelope.MessageType, envelope.Ciphertext, envelope.SenderInboxId, envelope.ConversationUserId, token)
            .ConfigureAwait(false);
        if (decoded is not { Frame.Operation: { LogicalTime: > 0 } operation } || decoded.Frame.Signal is not null ||
            !DirectConversationHistory.IsValid(operation, envelope.SenderUserId)) return false;
        var conversation = DirectConversationHistory.Apply(decoded.Conversation, operation, !own);
        var newMessage = !own && conversation.Unread > decoded.Conversation.Unread;
        var outbox = _state.Outbox;
        if (own && operation.Kind == DirectOperationKind.Delete)
            outbox = RedactOutgoing(outbox, peerId, operation.MessageId);
        if (own && operation.Kind != DirectOperationKind.Read &&
            (operation.Kind == DirectOperationKind.Delete || conversation.SearchIndex?.ContainsKey(operation.MessageId) == true) &&
            outbox.All(item => !(item.Operation.OperationId == operation.OperationId)))
        {
            // This device only observes the receipt. It never re-sends another installation's ciphertext.
            outbox = (DirectOutgoing[])[.. outbox, new DirectOutgoing(peerId, operation,
                new SendDirectMessageRequest(_state.InboxId, peerId, envelope.EnvelopeId, []),
                envelope.ExpiresAtUtc - Retention, DirectMessageDeliveryStatus.Queued, envelope.ExpiresAtUtc)];
        }
        var next = WithDecodedAccount(SetConversation(_state, conversation), decoded.AccountState) with
        {
            Outbox = outbox,
            Accepted =
            [
                .. _state.Accepted.Where(item => item.ExpiresAtUtc > DateTimeOffset.UtcNow),
                new DirectAccepted(envelope.SenderUserId, envelope.EnvelopeId, envelope.ExpiresAtUtc)
            ]
        };
        await SaveAsync(next, token).ConfigureAwait(false);
        if (!newMessage) return true;
        var arrival = new DirectMessageArrival(Key(peerId), operation.MessageId, envelope.NotificationTarget);
        if (_batchOriginal is not null) _batchArrivals.Add(arrival);
        else _received(arrival);
        return true;
    }

    private static DirectInboxState WithDecodedAccount(DirectInboxState state, string? accountState)
    {
        if (accountState is null) return state;
        var next = state with { AccountState = accountState };
        return next.PendingPreKeys.Count == 0 && DirectMessageCrypto.ReplenishKeys(accountState, 1).Value is { } keys
            ? WithKeys(next, keys)
            : next;
    }

    private async Task<DecodedFrame?> DecryptAsync(ServerContext context, Guid senderId,
        DirectMessagePublicIdentity identity, long senderGeneration, long recipientGeneration, Guid frameId,
        string sessionId, int messageType, string ciphertext, Guid senderInboxId, Guid conversationUserId,
        CancellationToken token, Guid invitationId = default, DirectSignalAction action = DirectSignalAction.Signal,
        bool peerRefreshed = false)
    {
        if (recipientGeneration != _state.Generation || senderGeneration <= 0 || _state.Identity is null ||
            senderInboxId == Guid.Empty || senderInboxId == _state.InboxId || messageType is not (0 or 1)) return null;
        var own = senderId == _profileId;
        var peerId = own ? conversationUserId : senderId;
        if (peerId == _profileId || !own && conversationUserId != _profileId) return null;
        var conversation = _state.Conversations.GetValueOrDefault(peerId);
        if (!peerRefreshed && (conversation?.PeerProfileKey is null || conversation.Blocked ||
            !own && invitationId != Guid.Empty && !HasSender()))
        {
            await ReadPeerAsync(context, peerId, token).ConfigureAwait(false);
            conversation = RequireConversation(peerId);
        }
        if (conversation is null || conversation.Blocked || invitationId != Guid.Empty && (own || !HasSender())) return null;
        var session = conversation.Sessions.GetValueOrDefault(sessionId);
        var result = session is null
            ? messageType == 0
                ? DirectMessageCrypto.CreateInboundSession(_state.AccountState!, identity.Curve25519IdentityKey,
                    ciphertext)
                : null
            : session.LocalGeneration == recipientGeneration && session.PeerGeneration == senderGeneration &&
              session.PeerInboxId == senderInboxId
                ? DirectMessageCrypto.Decrypt(session.State, messageType, ciphertext)
                : null;
        if (result?.Value is not { SessionState: { } ratchet } decrypted ||
            decrypted.SessionId != sessionId) return null;
        DirectPlaintext? frame;
        try
        {
            frame = JsonSerializer.Deserialize(decrypted.Plaintext, DirectMessageJsonContext.Default.DirectPlaintext);
        }
        catch (JsonException)
        {
            return null;
        }

        if (frame is null || frame.Version != 1 || frame.FrameId != frameId || frame.InstanceId != _instanceId ||
            frame.SenderId != senderId || frame.RecipientId != _profileId || frame.SenderIdentity != identity ||
            frame.RecipientIdentity != _state.Identity || frame.SenderGeneration != senderGeneration ||
            frame.RecipientGeneration != recipientGeneration || frame.SenderInboxId != senderInboxId ||
            frame.RecipientInboxId != _state.InboxId || frame.ConversationUserId != conversationUserId ||
            frame.InvitationId != invitationId || frame.Action != action ||
            !DirectDeviceIdentity.Verify(_instanceId, senderId, new DirectMessageDeviceDto(senderInboxId,
                frame.SenderDeviceId, "", identity, senderGeneration, false, frame.ProfilePublicKey, frame.DeviceSignature)))
            return null;
        // An offline copy remains verifiable even when its sending device was subsequently disconnected.
        var expected = own ? _state.ProfilePublicKey : conversation.PeerProfileKey;
        if (expected is not null && expected != frame.ProfilePublicKey) return null;
        if (!own && expected is null) conversation = conversation with { PeerProfileKey = frame.ProfilePublicKey };
        var usedAt = DateTimeOffset.UtcNow;
        var sessions = RetainSessions(conversation, usedAt);
        sessions[sessionId] = new DirectPeerSession(ratchet, recipientGeneration, senderGeneration,
            session?.MessagesSent ?? 0, usedAt, session?.CreatedUtc, senderInboxId);
        return new DecodedFrame(frame, conversation with { Sessions = sessions }, decrypted.AccountState);

        bool HasSender() => _directories.TryGetValue(peerId, out var peer) &&
            peer.Devices.Any(item => item.InboxId == senderInboxId && item.Identity == identity &&
                                     item.Generation == senderGeneration);
    }

    private static Dictionary<string, DirectPeerSession> RetainSessions(DirectConversation conversation,
        DateTimeOffset now)
    {
        var cutoff = now - SessionRetention;
        var sessions = new Dictionary<string, DirectPeerSession>();
        foreach (var (id, session) in conversation.Sessions)
            if (session.LastUsedUtc is null || session.LastUsedUtc >= cutoff)
                sessions.Add(id, session.LastUsedUtc is null ? session with { LastUsedUtc = now } : session);
        return sessions;
    }

    private async Task PrepareReadAsync(ServerContext context, DirectOutgoing pending, CancellationToken token)
    {
        var peer = await ReadPeerAsync(context, pending.PeerId, token).ConfigureAwait(false);
        var conversation = RequireConversation(pending.PeerId);
        if (!CanSendRead(conversation, pending) || peer.Devices.Count == 0) return;
        var (batch, updated) = await EncryptDeliveryAsync(context, conversation, peer,
            pending.Request.EnvelopeId, pending.Operation, token).ConfigureAwait(false);
        var encrypted = pending with { Request = batch, FirstAttemptUtc = DateTimeOffset.UtcNow };
        // Commit the ratchet together with the ciphertext so retries can reuse the exact same envelope.
        await SaveAsync(ReplaceOutgoing(SetConversation(_state, updated), pending, encrypted), token)
            .ConfigureAwait(false);
        Wake();
    }

    private static bool CanSendRead(DirectConversation conversation, DirectOutgoing item) =>
        conversation is { SendReadReceipts: true, Blocked: false, PendingIdentity: null, PeerProfileKey: not null } &&
        conversation.PeerProfileKey == item.ExpectedPeerKey;

    internal static DirectInboxState RecordDelivery(DirectInboxState state, DirectOutgoing outgoing, DirectOutgoing next)
    {
        state = ReplaceOutgoing(state, outgoing, next);
        if (outgoing.Status != DirectMessageDeliveryStatus.Unknown ||
            next.Status is not (DirectMessageDeliveryStatus.Queued or DirectMessageDeliveryStatus.Delivered) ||
            !next.IsMutation || !state.Conversations.TryGetValue(next.PeerId, out var current)) return state;
        var updated = DirectConversationHistory.Apply(current, next.Operation, false);
        if (next.Operation.Kind == DirectOperationKind.Delete)
            state = state with { Outbox = RedactOutgoing(state.Outbox, next.PeerId, next.Operation.MessageId) };
        return SetConversation(state, updated);
    }

    /// <summary>Runs a single worker batch without holding the inbox gate across sends or receipt queries.</summary>
    internal async Task FlushOutgoingAsync(ServerContext context, bool canRetryExpiredDeletes, CancellationToken token)
    {
        var snapshot = _publishedState;
        bool IsCurrent() => ReferenceEquals(_context, context) && context.SessionToken is not null &&
            _publishedState.Generation == snapshot.Generation && _publishedState.InboxId == snapshot.InboxId &&
            !_activationRequired && !_publishedState.NeedsActivation;

        DirectOutgoing[] work = [];
        await ExclusiveAsync(() =>
        {
            if (IsCurrent()) work = TakeDeliveryBatch();
            return Task.CompletedTask;
        }, token).ConfigureAwait(false);

        // Bound failed requests during an outage while allowing another conversation and the other queue to progress.
        const int failureLimit = 2;
        var waitingFailures = 0;
        var receiptFailures = 0;
        foreach (var outgoing in work)
        {
            if (!IsCurrent()) return;
            var waiting = IsWaitingForSend(outgoing);
            if ((waiting ? waitingFailures : receiptFailures) >= failureLimit) continue;
            var id = outgoing.Request.EnvelopeId;
            if (_deliveryRetryAfter.TryGetValue(id, out var retryAt))
            {
                if (_deliveryClock.GetUtcNow() < retryAt) continue;
                _deliveryRetryAfter.Remove(id);
            }

            var expired = false;
            Task<(DirectMessageReceiptDto? Receipt, bool RefreshDevices)>? exchange = null;
            await ExclusiveAsync(async () =>
            {
                // Starting the request and checking receipt permission are one local decision.
                if (!IsCurrent() || !_state.Outbox.Any(item => ReferenceEquals(item, outgoing))) return;
                if (outgoing.Operation.Kind == DirectOperationKind.Read &&
                    outgoing.Status == DirectMessageDeliveryStatus.Unknown)
                {
                    if (!CanSendRead(RequireConversation(outgoing.PeerId), outgoing)) return;
                    if (outgoing.Request.Copies.Count == 0)
                    {
                        try { await PrepareReadAsync(context, outgoing, token).ConfigureAwait(false); }
                        catch (Exception error) when (!token.IsCancellationRequested &&
                            error is AppApiException or HttpRequestException or DirectMessageActionException or DirectMessageCryptoException)
                        {
                            // Transient failures leave the intent intact without blocking unrelated conversations.
                        }
                        return;
                    }
                }
                if (outgoing.Status == DirectMessageDeliveryStatus.Expired || outgoing.ResultUnknown)
                {
                    if (canRetryExpiredDeletes)
                        await RetryExpiredDeleteAsync(context, outgoing, token).ConfigureAwait(false);
                    return;
                }

                // A local operation may have held the gate past the last permitted send.
                expired = _deliveryClock.GetUtcNow() >= (outgoing.ExpiresAtUtc ?? outgoing.FirstAttemptUtc + Retention);
                var send = outgoing.Status == DirectMessageDeliveryStatus.Unknown && !expired;
                if (send && RequireConversation(outgoing.PeerId).PendingIdentity is not null) return;
                exchange = ExchangeDeliveryAsync(context, outgoing, snapshot.InboxId, send, token);
            }, token).ConfigureAwait(false);
            if (exchange is null) continue;

            DirectMessageReceiptDto? receipt;
            bool refreshDevices;
            try
            {
                (receipt, refreshDevices) = await exchange.ConfigureAwait(false);
            }
            catch (AppApiException exception) when (exception.IsRateLimited)
            {
                _queryRetryAfter = DeliveryRetryAfter(exception);
                _deliveryRetryAfter[id] = _queryRetryAfter;
                continue;
            }
            catch (AppApiException exception) when (exception.StatusCode == 409)
            {
                // A receipt conflict concerns this installation, not the fate of an envelope.
                await ExclusiveAsync(() =>
                {
                    if (IsCurrent()) RequireActivationForLocalInboxConflict();
                    return Task.CompletedTask;
                }, token).ConfigureAwait(false);
                return;
            }
            catch (AppApiException exception) when (!token.IsCancellationRequested && IsTemporaryDeliveryFailure(exception))
            {
                DeferDelivery(exception);
                continue;
            }

            if (receipt is null || receipt.EnvelopeId != id || !Enum.IsDefined(receipt.Status) ||
                receipt.Status == DirectMessageDeliveryStatus.Read) continue;
            try
            {
                await ExclusiveAsync(() =>
                {
                    // A local clear, cancelled read receipt or redacted edit invalidates this exact request.
                    if (!IsCurrent() || !_state.Outbox.Any(item => ReferenceEquals(item, outgoing)))
                        return Task.CompletedTask;
                    return ApplyDeliveryAsync(context, outgoing, receipt, refreshDevices, expired, token);
                }, token).ConfigureAwait(false);
            }
            catch (AppApiException exception) when (refreshDevices && !token.IsCancellationRequested &&
                IsTemporaryDeliveryFailure(exception))
            {
                DeferDelivery(exception);
            }

            void DeferDelivery(AppApiException failure)
            {
                if (!IsCurrent()) return;
                _deliveryRetryAfter[id] = DeliveryRetryAfter(failure);
                var failures = waiting ? ++waitingFailures : ++receiptFailures;
                if (failures == 1)
                    _logger.WriteSafeFailure(failure, "DirectMessage.Sync.FlushOutgoing", instanceId: _instanceId);
                if (failures != failureLimit) return;
                // Resume after the last attempted operation, including in a batch shorter than the page size.
                if (waiting) _lastWaiting = id;
                else _lastReceipt = id;
            }
        }
    }

    private static bool IsTemporaryDeliveryFailure(AppApiException failure) =>
        failure.TrustChange is null && (failure.Code is AppApiError.Timeout or AppApiError.Unreachable ||
                                      failure.StatusCode is 408 or >= 500 and < 600);

    private static bool IsWaitingForSend(DirectOutgoing item) =>
        item is { Status: DirectMessageDeliveryStatus.Unknown, ResultUnknown: false };

    private DateTimeOffset DeliveryRetryAfter(AppApiException failure)
    {
        var delay = failure.RetryAfter is { } retry && retry > TimeSpan.Zero ? retry : TimeSpan.FromSeconds(20);
        return _deliveryClock.GetUtcNow() + delay;
    }

    private DirectOutgoing[] TakeDeliveryBatch()
    {
        var outbox = _state.Outbox;
        if (!ReferenceEquals(_scannedOutbox, outbox))
        {
            _waitingOutbox = [.. outbox.Where(IsWaitingForSend)];
            _monitoredOutbox = [.. outbox.Where(item => item.Status == DirectMessageDeliveryStatus.Queued ||
                                                    item.Operation.Kind == DirectOperationKind.Delete && item.ExpectedPeerKey is not null &&
                                                    (item.Status == DirectMessageDeliveryStatus.Expired ||
                                                     item.ResultUnknown))];
            _scannedOutbox = outbox;
            if (_deliveryRetryAfter.Count > 0)
            {
                var removed = _deliveryRetryAfter.Keys.Except(outbox.Select(item => item.Request.EnvelopeId)).ToArray();
                foreach (var id in removed) _deliveryRetryAfter.Remove(id);
            }
        }

        return [.. NextBatch(_waitingOutbox, ref _lastWaiting), .. NextBatch(_monitoredOutbox, ref _lastReceipt)];
    }

    private async Task<(DirectMessageReceiptDto? Receipt, bool RefreshDevices)> ExchangeDeliveryAsync(
        ServerContext context, DirectOutgoing outgoing, Guid inboxId, bool send, CancellationToken token)
    {
        if (send)
        {
            try
            {
                return (await _api.DirectMessageSendAsync(context, outgoing.Request, token).ConfigureAwait(false), false);
            }
            catch (AppApiException exception) when (exception.IsRateLimited)
            {
                // A full recipient queue is temporary and does not exhaust the query budget.
                _deliveryRetryAfter[outgoing.Request.EnvelopeId] = DeliveryRetryAfter(exception);
                return default;
            }
            catch (AppApiException exception) when (exception.StatusCode is 400 or 403)
            {
                return (new DirectMessageReceiptDto(outgoing.Request.EnvelopeId, DirectMessageDeliveryStatus.Rejected,
                    outgoing.ExpiresAtUtc), false);
            }
            catch (AppApiException exception) when (exception.StatusCode == 409)
            {
                // Check for a committed send before rebuilding any copies after a roster race.
            }
        }

        if (_deliveryClock.GetUtcNow() < _queryRetryAfter)
        {
            if (send) _deliveryRetryAfter[outgoing.Request.EnvelopeId] = _queryRetryAfter;
            return default;
        }

        var receipt = await _api.DirectMessageReceiptAsync(context, outgoing.Request.EnvelopeId, inboxId, token)
            .ConfigureAwait(false);
        return (receipt, send && receipt.Status == DirectMessageDeliveryStatus.Unknown);
    }

    private async Task ApplyDeliveryAsync(ServerContext context, DirectOutgoing outgoing, DirectMessageReceiptDto receipt,
        bool refreshDevices, bool expired, CancellationToken token)
    {
        if (refreshDevices)
        {
            var peer = await ReadPeerAsync(context, outgoing.PeerId, token).ConfigureAwait(false);
            var current = RequireConversation(outgoing.PeerId);
            if (current.PendingIdentity is not null || outgoing.Operation.Kind == DirectOperationKind.Read &&
                !CanSendRead(current, outgoing)) return;
            if (peer is { IsBlocked: false, Devices.Count: > 0 } && current.PeerProfileKey == outgoing.ExpectedPeerKey)
            {
                var (batch, updated) = await EncryptDeliveryAsync(context, current, peer,
                    outgoing.Request.EnvelopeId, outgoing.Operation, token, outgoing.Request).ConfigureAwait(false);
                if (!batch.Copies.SequenceEqual(outgoing.Request.Copies))
                {
                    await SaveAsync(ReplaceOutgoing(SetConversation(_state, updated), outgoing,
                        outgoing with { Request = batch }), token).ConfigureAwait(false);
                    Wake();
                    return;
                }
            }
            receipt = receipt with { Status = DirectMessageDeliveryStatus.Rejected };
        }

        if (outgoing.Status == DirectMessageDeliveryStatus.Queued && receipt.Status == DirectMessageDeliveryStatus.Unknown)
        {
            // A missing retained receipt cannot authorize a second send.
            if (!expired) return;
            receipt = receipt with { Status = DirectMessageDeliveryStatus.Expired };
        }

        var next = outgoing with
        {
            Status = receipt.Status,
            ExpiresAtUtc = receipt.ExpiresAtUtc ?? outgoing.ExpiresAtUtc,
            ResultUnknown = receipt.Status == DirectMessageDeliveryStatus.Unknown && expired
        };
        if (next.ResultUnknown || next.Status is DirectMessageDeliveryStatus.Delivered or
                DirectMessageDeliveryStatus.Expired or DirectMessageDeliveryStatus.Rejected)
            next = next with { Request = next.Request with { Copies = [] } };
        if (next == outgoing) return;

        await SaveAsync(RecordDelivery(_state, outgoing, next), token).ConfigureAwait(false);
        if (_historyDelivery.ConfirmOutgoing(next)) RequestHistorySync();
        if (next.Status is DirectMessageDeliveryStatus.Expired or DirectMessageDeliveryStatus.Rejected)
            _changed();
    }

    private async Task RetryExpiredDeleteAsync(ServerContext context, DirectOutgoing outgoing, CancellationToken token)
    {
        var peerId = outgoing.PeerId;
        DirectMessagePeerDto peer;
        try
        {
            peer = await ReadPeerAsync(context, peerId, token).ConfigureAwait(false);
        }
        catch (AppApiException error) when (!token.IsCancellationRequested && error.StatusCode is 403 or 404)
        {
            await StopRetryingAsync().ConfigureAwait(false);
            return;
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is AppApiException or HttpRequestException or DirectMessageActionException)
        {
            // Leave the deletion pending without starving receipts for other conversations.
            return;
        }

        var conversation = RequireConversation(peerId);
        if (conversation.PeerProfileKey != outgoing.ExpectedPeerKey)
        {
            await StopRetryingAsync().ConfigureAwait(false);
            return;
        }
        if (peer.IsBlocked || conversation.PendingIdentity is not null || !peer.Devices.Any(item => item.IsOnline)) return;

        (SendDirectMessageRequest Request, DirectConversation Conversation) delivery;
        try
        {
            delivery = await EncryptDeliveryAsync(context, conversation, peer, Guid.NewGuid(), outgoing.Operation, token)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is AppApiException or HttpRequestException or DirectMessageActionException or DirectMessageCryptoException)
        {
            return;
        }
        var retry = new DirectOutgoing(peerId, outgoing.Operation, delivery.Request, DateTimeOffset.UtcNow,
            ExpectedPeerKey: delivery.Conversation.PeerProfileKey);
        await SaveAsync(ReplaceOutgoing(SetConversation(_state, delivery.Conversation), outgoing, retry), token)
            .ConfigureAwait(false);
        Wake();
        return;

        // Losing the peer only revokes permission to retry. It says nothing about the original delivery.
        Task StopRetryingAsync() => SaveAsync(ReplaceOutgoing(_state, outgoing, outgoing with
        {
            ExpectedPeerKey = null,
            Request = outgoing.Request with { Copies = [] }
        }), token);
    }

    private static DirectOutgoing[] NextBatch(DirectOutgoing[] items, ref Guid cursor)
    {
        const int size = 16;
        if (items.Length == 0)
        {
            cursor = Guid.Empty;
            return [];
        }

        var last = cursor;
        var start = Array.FindIndex(items, item => item.Request.EnvelopeId == last) + 1;
        var batch = items.Skip(start).Concat(items.Take(start)).Take(size).ToArray();
        cursor = batch[^1].Request.EnvelopeId;
        return batch;
    }

    private static DirectInboxState ReplaceOutgoing(DirectInboxState state, DirectOutgoing previous,
        DirectOutgoing next) =>
        state with
        {
            Outbox = (DirectOutgoing[])[.. state.Outbox
                .Select(item => item.Request.EnvelopeId == previous.Request.EnvelopeId ? next : item)]
        };

    private DateTimeOffset NextOperationUtc()
    {
        var now = DateTimeOffset.UtcNow;
        if (_lastLocalOperationUtc is null || now > _lastLocalOperationUtc.Value)
            return (_lastLocalOperationUtc = now).Value;
        return (_lastLocalOperationUtc = _lastLocalOperationUtc.Value == DateTimeOffset.MaxValue
            ? _lastLocalOperationUtc.Value
            : _lastLocalOperationUtc.Value.AddTicks(1)).Value;
    }

    private long _lastSignalOverflowLog;

    internal void OnSignal(DirectMessageSignalNotice notice)
    {
        if (notice.Ciphertext.Length > DirectMessageLimits.MaxSignalCharacters) return;
        if (_signals.Writer.TryWrite(notice))
        {
            Wake();
            return;
        }
        var now = Environment.TickCount64;
        var previous = Volatile.Read(ref _lastSignalOverflowLog);
        if (now - previous >= 10_000 && Interlocked.CompareExchange(ref _lastSignalOverflowLog, now, previous) == previous)
            _logger.Warning("Direct message signal queue is full for instance {InstanceId} and profile {ProfileId}",
                _instanceId, _profileId);
    }

    private sealed record DecodedFrame(DirectPlaintext Frame, DirectConversation Conversation, string? AccountState);
}
