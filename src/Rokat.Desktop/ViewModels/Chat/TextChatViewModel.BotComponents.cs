using System.Collections.ObjectModel;
using Avalonia.Threading;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Keeps independent bot operations and private reply rows in connection-scoped memory.</summary>
public sealed partial class TextChatViewModel
{
    private readonly ITextRealtimeClient? _botRealtime;
    private readonly BotInteractionState _botState = new();
    private IReadOnlyDictionary<Guid, BotChatAttempt> BotAttempts => _botState.Attempts;
    private IReadOnlyDictionary<Guid, ChatMessageItem> BotTransientRows => _botState.Rows;
    public ObservableCollection<BotPrivateMessageItem> BotPrivateMessages => _botState.PrivateMessages;

    internal DateTimeOffset BotServerNow =>
        (_apis.Bots as IServerClock)?.GetServerUtcNow(ServerAddress) ?? DateTimeOffset.UtcNow;

    private BotChatAttempt NewBotAttempt(BotInteractionRequest? command, BotComponentInvokeRequest? callback,
        Guid authorId, string author, string route, BotInteractionSubmitRequest? submission = null,
        Guid? parentInteractionId = null, BotChatAttempt? parent = null)
    {
        // Fail visibly before evicting any active request or private reply.
        if (BotAttempts.Count >= 256) throw new InvalidOperationException(Strings.Get("BotTemporaryLimit"));
        var id = command?.RequestId ?? callback?.RequestId ?? submission!.RequestId;
        var channelId = command?.ChannelId ?? SelectedSummary!.Id;
        var message = new MessageDto(id, channelId, 0, authorId, author, command?.Arguments, BotServerNow,
            null, 1, false, id, IsBot: true);
        var row = CreateMessageRow(message, SelectedSummary!);
        var attempt = new BotChatAttempt
        {
            RequestId = id,
            ChannelId = channelId,
            InstallationId = command?.InstallationId ?? callback?.InstallationId ?? parent!.InstallationId,
            Command = command,
            Callback = callback,
            Submission = submission,
            ParentInteractionId = parentInteractionId,
            PresentationSourceId = parent?.PresentationSourceId ?? parent?.Callback?.SourceId ?? parent?.RequestId,
            Row = row,
            Lifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken)
        };
        row.ConfigureBotTransient(false, route, TextValue.Resource("BotExecuting"),
            () => SendBotAttemptAsync(attempt, attempt.Files), () => DismissBotAttempt(attempt),
            () => CancelBotAttemptAsync(attempt));
        _botState.AddAttempt(attempt, message.CreatedAt);
        RefreshBotTimeline();
        return attempt;
    }

    private async Task SendBotAttemptAsync(BotChatAttempt attempt, IReadOnlyList<FileAttachmentDraft> files)
    {
        if (attempt.Sending || attempt.Dismissed || _lifetimeToken.IsCancellationRequested) return;
        if (attempt.RetryNotBefore is { } nextRetry && nextRetry > BotServerNow)
        {
            attempt.Row.SetBotOperationError(TextValue.Format(TextValue.Resource("BotRetryDelay"),
                Math.Max(1, (int)Math.Ceiling((nextRetry - BotServerNow).TotalSeconds))));
            return;
        }

        attempt.Row.SetBotOperationError(string.Empty);
        var token = attempt.Lifetime.Token;
        var tracksFileTransfer = files.Count > 0 || attempt.Command?.AttachmentIds is { Count: > 0 } ||
                                 attempt.Submission?.AttachmentIds is { Count: > 0 };
        attempt.Sending = true;
        attempt.Files = files;
        attempt.Row.SetBotStatus(TextValue.Resource("BotExecuting"), false);
        RefreshBotOperationPresentation();
        if (tracksFileTransfer) BeginBotFileTransfer();
        try
        {
            RequireFileAccess();
            if (attempt.Command is { } command && files.Count > 0)
            {
                var ids = (command.AttachmentIds ?? []).ToList();
                foreach (var file in files)
                {
                    RequireFileAccess();
                    var source = new FileInfo(file.SourcePath);
                    if (!source.Exists || source.Length != file.Size ||
                        source.LastWriteTimeUtc != file.SourceModifiedUtc)
                        throw new InvalidDataException("The selected file changed.");
                    var uploaded = await _fileTransfers.UploadAsync(file.FileName, file.ContentType, file.Size,
                        source.OpenRead, attempt.ChannelId, null, token);
                    _fileTransfers.ForgetFinished(uploaded.TransferId);
                    RequireFileAccess();
                    ids.Add(uploaded.UploadId ?? throw new InvalidDataException("The upload has no identity."));
                    attempt.Command = command = command with { AttachmentIds = (Guid[])[.. ids] };
                    attempt.Files = (FileAttachmentDraft[])[.. attempt.Files.Skip(1)];
                }
            }

            if (attempt.Dismissed || token.IsCancellationRequested) return;
            RequireFileAccess();
            var interaction = attempt.Command is { } request
                ? await _apis.Bots.InvokeBotCommandAsync(ServerAddress, _featureAccessToken, request, token)
                : attempt.Submission is { } submission
                    ? await _apis.Bots.SubmitBotInteractionAsync(ServerAddress, _featureAccessToken,
                        attempt.ParentInteractionId!.Value, submission, token)
                    : await _apis.Bots.InvokeBotComponentAsync(ServerAddress, _featureAccessToken, attempt.Callback!,
                        token);
            if (_lifetimeToken.IsCancellationRequested || attempt.Dismissed ||
                !BotAttempts.ContainsKey(attempt.RequestId)) return;
            ApplyBotInteraction(attempt, interaction);
            if (!attempt.Observing) _ = ObserveBotAttemptAsync(attempt);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (exception is AppApiException { RetryAfter: { } delay }) attempt.RetryNotBefore = BotServerNow + delay;
            if (!attempt.Dismissed && !_lifetimeToken.IsCancellationRequested)
            {
                var canRetry = exception is not AppApiException
                {
                    ServerCode: "BotSourceVersionConflict" or "BotComponentExpired" or "BotComponentUnavailable"
                    or "Forbidden"
                };
                attempt.Row.SetBotStatus(TextValue.Resource("BotCommandFailed"), canRetry);
                if (exception is AppApiException apiError)
                {
                    attempt.Row.SetBotTransportError(apiError.ServerCode, apiError.RequestId);
                    attempt.Row.SetBotOperationError(TextValue.Resource(apiError.ServerCode switch
                    {
                        "BotSourceVersionConflict" => "BotActionStale",
                        "BotComponentExpired" => "BotComponentExpired",
                        _ => "BotCommandFailed"
                    }));
                }

                RefreshBotOperationPresentation();
            }
        }
        finally
        {
            attempt.Sending = false;
            if (tracksFileTransfer) EndBotFileTransfer();
        }
        void RequireFileAccess()
        {
            if (tracksFileTransfer && (!_coordinator.IsChannelReadable(attempt.ChannelId) ||
                !_coordinator.GetChannelPermissions(attempt.ChannelId).HasFlag(ChannelPermission.AttachFiles)))
                throw new UnauthorizedAccessException("File access changed.");
        }
    }

    private void ApplyBotInteraction(BotChatAttempt attempt, BotInteractionDto interaction, long? refresh = null)
    {
        if (attempt.Dismissed || interaction.UserId != UserId || interaction.ChannelId != attempt.ChannelId ||
            interaction.InstallationId != attempt.InstallationId ||
            attempt.Interaction is { } previous && previous.Id != interaction.Id) return;

        // Replies are versioned independently. Request order only breaks ties between snapshots
        // of the same interaction version, never a newer server revision.
        var sequence = refresh ?? ++attempt.RefreshSequence;
        attempt.LastSuccessfulRefresh = Math.Max(attempt.LastSuccessfulRefresh, sequence);
        var superseded = attempt.Interaction is { } current && (interaction.Version < current.Version ||
            interaction.Version == current.Version && sequence < attempt.SnapshotSequence);
        if (!superseded)
        {
            attempt.SnapshotSequence = sequence;
            attempt.Interaction = interaction;
            attempt.Row.SetBotStatus(
                TextValue.Resource(interaction.State == "Pending" ? "BotExecuting" : "BotInteraction" + interaction.State),
                false);
            attempt.Row.SetBotExecution(interaction);
            RefreshNativeBotInput(attempt, interaction);
        }

        var replies = (interaction.Messages ?? []).Where(x => x.Visibility == "Private").ToArray();
        // A full snapshot can lose private bodies without changing the durable interaction
        // version (for example after a server restart). Thin receipts omit Messages altogether.
        if (!superseded && interaction.Messages is not null && attempt.ReplyIds.Count != 0)
        {
            var present = replies.Select(reply => reply.Id).ToHashSet();
            foreach (var id in attempt.ReplyIds)
                if (!present.Contains(id) && BotTransientRows.ContainsKey(id)) RemoveBotReply(id);
        }

        var changed = !superseded;
        var ordinal = 0;
        foreach (var reply in replies)
        {
            // A delayed GET can carry an edit or deletion, but must not resurrect a missing reply.
            if (superseded && (!attempt.ReplyIds.Contains(reply.Id) ||
                !BotTransientRows.TryGetValue(reply.Id, out var shown) || reply.Version <= shown.BotSourceVersion))
                continue;
            attempt.ReplyIds.Add(reply.Id);
            if (!_botState.AcceptReply(reply.Id, reply.Version)) continue;
            changed = true;
            if (reply.Deleted)
            {
                RemoveBotReply(reply.Id);
                continue;
            }

            var dto = new MessageDto(reply.Id, interaction.ChannelId, 0, interaction.BotProfileId,
                interaction.BotDisplayName,
                reply.Message.Text, reply.CreatedAt, null, reply.Version, false, reply.Id,
                Attachments: reply.Attachments, IsBot: true, BotContent: reply.Message,
                BotInstallationId: interaction.InstallationId, BotSourceId: reply.Id, BotSourceVersion: reply.Version);
            if (BotTransientRows.TryGetValue(reply.Id, out var row))
            {
                row.Update(dto);
            }
            else
            {
                row = CreateMessageRow(dto,
                    SelectedSummary?.Id == attempt.ChannelId
                        ? SelectedSummary
                        : _coordinator.Channels.First(x => x.Id == attempt.ChannelId));
                row.ConfigureBotTransient(true, attempt.Row.BotCommandRoute, TextValue.Resource("BotPrivateResponse"),
                    null, () => DismissBotReply(reply.Id));
            }

            var anchor = superseded
                ? _botState.Order(reply.Id, reply.CreatedAt)
                : attempt.Row.Message.CreatedAt.AddTicks(++ordinal);
            var privateItem = new BotPrivateMessageItem(interaction.InstallationId, reply.Id, reply.Version,
                reply.Message,
                interaction.BotDisplayName, "Private", this, reply.Attachments);
            _botState.SetReplyRow(reply.Id, row, anchor, privateItem);
        }

        if (changed) RefreshBotTimeline();
    }

    private async Task ObserveBotAttemptAsync(BotChatAttempt attempt)
    {
        attempt.Observing = true;
        var token = attempt.Lifetime.Token;
        try
        {
            while (!_lifetimeToken.IsCancellationRequested && attempt is { Dismissed: false, Interaction: { } current })
            {
                var remaining = current.ExpiresAt - BotServerNow;
                if (remaining <= TimeSpan.Zero)
                {
                    DismissBotAttempt(attempt);
                    return;
                }

                if (current.State is not ("Pending" or "CancellationRequested" or "WaitingForInput"))
                {
                    await Task.Delay(remaining, token);
                    if (!attempt.Dismissed) DismissBotAttempt(attempt);
                    return;
                }

                await Task.Delay(TimeSpan.FromSeconds(2), token);
                await RefreshBotAttemptAsync(attempt);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            attempt.Observing = false;
        }
    }

    private async Task RefreshBotAttemptAsync(BotChatAttempt attempt)
    {
        if (attempt.Interaction is not { } current || attempt.Dismissed) return;
        var refresh = ++attempt.RefreshSequence;
        try
        {
            var updated = await _apis.Bots.GetBotInteractionAsync(ServerAddress, _featureAccessToken, current.Id,
                attempt.Lifetime.Token);
            if (_lifetimeToken.IsCancellationRequested || attempt.Dismissed || updated.Id != current.Id) return;
            ApplyBotInteraction(attempt, updated, refresh);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (AppApiException exception) when (exception.ServerCode is "Forbidden" or "BotInteractionNotFound"
                                                    or "BotInteractionCancelled")
        {
            if (refresh >= attempt.LastSuccessfulRefresh) DismissBotAttempt(attempt);
        }
        catch
        {
            /* A temporary transport loss does not discard displayed replies. */
        }
    }

    private Task OnBotInteractionChangedAsync(BotInteractionChangedNotice notice)
    {
        return Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (_lifetimeToken.IsCancellationRequested) return;
            var attempt = BotAttempts.Values.FirstOrDefault(x => x.Interaction?.Id == notice.InteractionId);
            if (attempt is not null) await RefreshBotAttemptAsync(attempt);
        });
    }

    public async Task InvokeBotComponentAsync(Guid installationId, Guid sourceId, BotComponentDto component,
        IReadOnlyList<string>? values, CancellationToken cancellationToken, long? sourceVersion)
    {
        if (!CanUseBotCommands || component.Disabled || SelectedSummary is null ||
            installationId == Guid.Empty || sourceId == Guid.Empty || sourceVersion is not long observedVersion ||
            observedVersion < 1)
            throw new InvalidOperationException(Strings.Get("BotComponentUnavailable"));
        // Retry only the same observed control; an updated card creates a fresh action.
        var existing = BotAttempts.Values.FirstOrDefault(x =>
            x.Callback is { } callback && callback.InstallationId == installationId &&
            callback.SourceId == sourceId && callback.ComponentKey == component.ComponentKey &&
            callback.SourceVersion == observedVersion &&
            (callback.Values ?? []).SequenceEqual(values ?? []) && (x.Sending || x.Row.CanRetryBot));
        if (existing is not null)
        {
            await SendBotAttemptAsync(existing, existing.Files);
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var source = BotTransientRows.GetValueOrDefault(sourceId) ??
                     Messages.FirstOrDefault(x => x.BotSourceId == sourceId);
        var attempt = NewBotAttempt(null, new BotComponentInvokeRequest(Guid.NewGuid(), installationId, sourceId,
                component.ComponentKey, observedVersion, values),
            source?.Message.AuthorId ?? Guid.Empty, source?.AuthorDisplayName ?? Strings.Get("BotBadge"),
            component.Label);
        await SendBotAttemptAsync(attempt, []);
    }

    private async Task CancelBotAttemptAsync(BotChatAttempt attempt)
    {
        if (attempt.Cancelling || attempt.Dismissed || attempt.Interaction is not
            { State: "Pending" or "WaitingForInput" } current) return;
        attempt.Cancelling = true;
        attempt.Row.SetBotCancelBusy(true);
        attempt.CancellationRequest ??= new BotInteractionCancelRequest(Guid.NewGuid(), current.Version);
        try
        {
            var updated = await _apis.Bots.CancelBotInteractionAsync(ServerAddress, _featureAccessToken,
                current.Id, attempt.CancellationRequest, attempt.Lifetime.Token);
            if (!attempt.Dismissed && !_lifetimeToken.IsCancellationRequested) ApplyBotInteraction(attempt, updated);
        }
        catch (OperationCanceledException) when (attempt.Dismissed || _lifetimeToken.IsCancellationRequested)
        {
        }
        catch (AppApiException exception) when (exception.ServerCode == "Conflict")
        {
            attempt.CancellationRequest = null;
            await RefreshBotAttemptAsync(attempt);
            if (!attempt.Dismissed) attempt.Row.SetBotOperationError(TextValue.Resource("BotCancelConflict"));
        }
        catch
        {
            if (!attempt.Dismissed) attempt.Row.SetBotOperationError(TextValue.Resource("BotCancelFailed"));
        }
        finally
        {
            attempt.Cancelling = false;
            if (!attempt.Dismissed)
                attempt.Row.SetBotCancelBusy(attempt.Interaction?.State is not ("Pending" or "WaitingForInput"));
        }
    }

    private IEnumerable<MessageDto> GetBotTimeline(Guid channelId)
    {
        return BotTransientRows.Values
            .Where(x => x.Message.ChannelId == channelId &&
                        (!BotAttempts.TryGetValue(x.Message.MessageId, out var attempt) ||
                         attempt.Command is not null))
            .Select(x => x.Message);
    }

    private void RefreshBotOperationPresentation()
    {
        foreach (var attempt in BotAttempts.Values)
            if (attempt.Interaction is { } interaction)
                RefreshNativeBotInput(attempt, interaction);
        var callbacks = BotAttempts.Values.Where(attempt =>
                !attempt.Dismissed && (attempt.Callback is not null || attempt.Submission is not null))
            .OrderByDescending(attempt => attempt.Row.IsBotPending)
            .ThenByDescending(attempt => attempt.Row.IsBotStatusError)
            .ThenByDescending(attempt => attempt.Row.Message.CreatedAt)
            .ToLookup(attempt => (attempt.InstallationId,
                attempt.Callback?.SourceId ?? attempt.PresentationSourceId ?? Guid.Empty));
        foreach (var row in Messages)
            if (row is { IsTransientBot: true, IsBotPrivateMessage: false })
            {
                var owner = BotAttempts.GetValueOrDefault(row.Message.MessageId);
                row.SetBotOperation(callbacks[(owner?.InstallationId ?? Guid.Empty, row.Message.MessageId)]
                    .FirstOrDefault()?.Row ?? row);
            }
            else
            {
                row.SetBotOperation(row.IsDeleted
                    ? null
                    : callbacks[(row.BotInstallationId, row.BotSourceId)].FirstOrDefault()?.Row);
            }
    }

    private DateTimeOffset BotTimelineOrder(MessageDto message)
    {
        return _botState.Order(message.MessageId, message.CreatedAt);
    }

    private void RefreshBotTimeline()
    {
        Downloads.CancelUnavailableBotDownloads((resultId, attachment) =>
            IsBotMessageFileAvailable(resultId, attachment, requireSelectedChannel: false));
        _messageSnapshot = null;
        RefreshMessages();
    }

    private void RemoveBotReply(Guid id)
    {
        _botState.RemoveReply(id);
    }

    private void DismissBotReply(Guid id)
    {
        _botState.DismissReply(id);
        RefreshBotTimeline();
    }

    private void DismissBotAttempt(BotChatAttempt attempt)
    {
        if (attempt.Dismissed) return;
        attempt.Dismissed = true;
        attempt.Row.BotInputSession?.Dispose();
        attempt.Row.SetBotInputSession(null);
        attempt.Row.ClearBotNotice();
        attempt.Lifetime.Cancel();
        attempt.Lifetime.Dispose();
        _botState.RemoveAttempt(attempt);

        attempt.Interaction = null;
        attempt.Files = [];
        attempt.Command = null;
        RefreshBotTimeline();
    }

    private void ClearBotInteractionPresentation(Guid? channelId = null)
    {
        foreach (var attempt in BotAttempts.Values.Where(x => channelId is null || x.ChannelId == channelId).ToArray())
            DismissBotAttempt(attempt);
        if (channelId is not null) return;

        _botState.ClearReplyHistory();
    }
}
