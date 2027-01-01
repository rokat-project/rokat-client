using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Files;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Builds message drafts and submits attachments for the selected channel.</summary>
public sealed partial class TextChatViewModel
{
    private readonly SemaphoreSlim _attachmentSelectionGate = new(1, 1);
    private object? _messageAttachmentPickerOwner;
    private CancellationToken _messageAttachmentPickerLifetime;
    private Func<CancellationToken, Task<IReadOnlyList<string>>>? _pickMessageAttachmentPathsAsync;

    internal void AttachMessageAttachmentPicker(object owner,
        Func<CancellationToken, Task<IReadOnlyList<string>>> pickPathsAsync,
        CancellationToken lifetime)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(pickPathsAsync);
        _messageAttachmentPickerOwner = owner;
        _messageAttachmentPickerLifetime = lifetime;
        _pickMessageAttachmentPathsAsync = pickPathsAsync;
    }

    internal void DetachMessageAttachmentPicker(object owner)
    {
        if (!ReferenceEquals(_messageAttachmentPickerOwner, owner)) return;
        _messageAttachmentPickerOwner = null;
        _messageAttachmentPickerLifetime = CancellationToken.None;
        _pickMessageAttachmentPathsAsync = null;
    }

    private bool CanSend()
    {
        return Composer.CanSubmit(CanCompose, CanAttachFiles, _attachmentSubmissionPending);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task PickMessageAttachmentsAsync()
    {
        return _pickMessageAttachmentPathsAsync is { } pickPathsAsync
            ? SelectAttachmentsFromPickerAsync(pickPathsAsync, _messageAttachmentPickerLifetime)
            : Task.CompletedTask;
    }

    private async Task SelectAttachmentsFromPickerAsync(
        Func<CancellationToken, Task<IReadOnlyList<string>>> pickPathsAsync, CancellationToken pickerLifetime)
    {
        if (_lifetimeToken.IsCancellationRequested || pickerLifetime.IsCancellationRequested || !CanAttachFiles ||
            SelectedSummary is not { } channel) return;
        var selectionLifetime = _historySelectionLifetime.Token;
        var attachmentScope = Composer.AttachmentScopeVersion;
        if (selectionLifetime.IsCancellationRequested) return;

        try
        {
            var paths = await pickPathsAsync(pickerLifetime);
            if (paths.Count == 0 || !IsCurrent()) return;

            await SelectAttachmentsAsync(paths, channel.Id, pickerLifetime, selectionLifetime);
        }
        catch (Exception)
        {
            if (IsCurrent()) ShowAttachmentError();
        }

        return;

        bool IsCurrent() => !_lifetimeToken.IsCancellationRequested && !pickerLifetime.IsCancellationRequested &&
                            !selectionLifetime.IsCancellationRequested && CanAttachFiles &&
                            SelectedSummary?.Id == channel.Id && Composer.AttachmentScopeVersion == attachmentScope;
    }

    public Task SelectAttachmentsAsync(IEnumerable<string> paths, Guid channelId)
    {
        return SelectAttachmentsAsync(paths, channelId, CancellationToken.None, _historySelectionLifetime.Token);
    }

    private async Task SelectAttachmentsAsync(IEnumerable<string> paths, Guid channelId,
        CancellationToken pickerLifetime, CancellationToken selectionLifetime)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken, pickerLifetime, selectionLifetime);
        var token = request.Token;
        var attachmentScope = Composer.AttachmentScopeVersion;
        if (!IsCurrent()) return;
        try
        {
            await _attachmentSelectionGate.WaitAsync(token);
            try
            {
                if (!IsCurrent()) return;
                var selection = paths.ToArray();
                if (selection.Length == 0) return;
                var limits = await _fileTransfers.RefreshPolicyAsync(token);
                if (!IsCurrent()) return;
                _fileLimits = limits;

                var rejections = new List<TextValue>();
                foreach (var path in selection)
                {
                    if (TrySelectAttachment(path, limits) is { } reason)
                        rejections.Add(TextValue.Resource("ChatAttachmentSelectionRejected", Path.GetFileName(path), reason));
                }

                AttachmentErrorText = string.Empty;
                var added = selection.Length - rejections.Count;
                Composer.AttachmentSelection = new AttachmentSelectionResult(added, rejections,
                    selection.Length == 1 && added == 1 ? Path.GetFileName(selection[0]) : null);
            }
            finally
            {
                _attachmentSelectionGate.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (IsCurrent())
                AttachmentErrorText = FileTransferErrorText.Describe(exception) ??
                                      TextValue.Resource("UiCouldNotReadTheServerFilePolicyRetry");
        }

        return;

        bool IsCurrent() => !token.IsCancellationRequested && CanAttachFiles && SelectedSummary?.Id == channelId &&
                            Composer.AttachmentScopeVersion == attachmentScope;
    }

    /// <summary>Validates one local file and reports its rejection without affecting the rest of the selection.</summary>
    private TextValue? TrySelectAttachment(string path, FileTransferLimits limits)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
                return TextValue.Resource("UiCouldNotOpenTheFileCheckThatItExists");
            if (file.Length == 0)
                return TextValue.Resource("UiFileEmpty");

            if (file.Length > limits.MaxFileSizeBytes)
                return TextValue.Resource("UiFileTooLarge");
            if (DraftAttachments.Any(item => item.SourcePath == file.FullName))
                return TextValue.Resource("ChatAttachmentSelectionDuplicate");

            var selected =
                new FileAttachmentDraft(Guid.NewGuid(), file.Name, file.Length, file.FullName, file.LastWriteTimeUtc);
            return Composer.AddAttachment(selected)
                ? null
                : TextValue.Resource("UiMessageAttachmentSizeOrCountLimitExceeded");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return TextValue.Resource("UiCouldNotOpenTheFileCheckThatItExists");
        }
    }

    /// <summary>Removes a file from the current message draft.</summary>
    [RelayCommand]
    private void RemoveDraftAttachment(Guid draftId)
    {
        Composer.RemoveAttachment(draftId);
        AttachmentErrorText = string.Empty;
    }

    private void BeginReply(Models.Chat.ChatMessageItem item)
    {
        if (!CanCompose || !item.CanReply) return;
        // An explicit selection supersedes an in-flight submission even when the row is unchanged.
        _replySelectionVersion++;
        ReplyTarget = item;
    }

    [RelayCommand]
    [Client.Core.ClientOperation("composer.cancel-reply",
        GraphicalOnlyReason = "Clears the reply field in the graphical composer.")]
    private void CancelReply()
    {
        ReplyTarget = null;
    }

    [RelayCommand(CanExecute = nameof(CanSend))]
    [Client.Core.ClientOperation("text.send")]
    [Client.Core.ClientOperation("text.send-files")]
    [Client.Core.ClientOperation("bot.invoke")]
    private Task SendAsync()
    {
        var channel = SelectedSummary;
        if (!CanSend() || channel is null) return Task.CompletedTask;
        if (BotComposerState.ModeFor(Draft, CanUseBotCommands) == BotComposerMode.Command)
            return InvokeBotCommandAsync();
        var content = Draft;
        if (RequireMassMentionConfirmation(channel.Id, content)) return Task.CompletedTask;
        var replyTarget = ReplyTarget;
        var attachments = DraftAttachments.ToArray();
        if (attachments.Length > 0) return SubmitAttachmentsAsync(channel.Id, content, replyTarget, attachments);

        try
        {
            var replyPreview = replyTarget is null
                ? null
                : new ReplyPreviewDto(replyTarget.Message.MessageId,
                    replyTarget.Message.AuthorId, replyTarget.AuthorDisplayName,
                    replyTarget.Message.AuthorAvatarVersion,
                    replyTarget.Message.Content, replyTarget.IsDeleted, false, replyTarget.Attachments,
                    replyTarget.Message.IsBot, replyTarget.Message.IsWebhook)
                {
                    SourceVersion = replyTarget.Message.Version
                };
            _coordinator.QueueMessage(channel.Id, content, replyToMessageId: replyTarget?.Message.MessageId,
                attachmentIds: [], replyPreview: replyPreview);
            Draft = string.Empty;
            ReplyTarget = null;
            DraftAttachments.Clear();
            Composer.AttachmentSelection = null;
            RefreshMessages();
            StartBackgroundOperation(() => Task.Run(FlushMessagesAsync, _lifetimeToken));
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            ShowActionError(exception, owner: $"send:{channel.Id}", channelId: channel.Id);
        }

        return Task.CompletedTask;
    }

    private async Task SubmitAttachmentsAsync(Guid channelId, string content, Models.Chat.ChatMessageItem? replyTarget,
        FileAttachmentDraft[] attachments)
    {
        // Navigation cancels preparation. Once queued, the upload belongs to the session.
        using var preparation = CancellationTokenSource.CreateLinkedTokenSource(
            _lifetimeToken, _historySelectionLifetime.Token);
        var replyVersion = _replySelectionVersion;
        var attachmentScope = Composer.AttachmentScopeVersion;
        bool IsCurrent() => !preparation.IsCancellationRequested && CanAttachFiles && SelectedSummary?.Id == channelId &&
                            _replySelectionVersion == replyVersion && Composer.AttachmentScopeVersion == attachmentScope &&
                            Draft == content && DraftAttachments.SequenceEqual(attachments);

        _attachmentSubmissionPending = true;
        SendCommand.NotifyCanExecuteChanged();
        try
        {
            var limits = await _fileTransfers.RefreshPolicyAsync(preparation.Token);
            if (!IsCurrent()) return;
            _fileLimits = limits;
            if (attachments.Any(file => file.Size > _fileLimits.MaxFileSizeBytes))
                throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.FileTooLarge);
            var errors = await Task.Run(() => LocalAttachmentPreflight.Validate(attachments), preparation.Token);
            if (!IsCurrent()) return;
            if (errors.Count != 0)
            {
                AttachmentErrorText = TextValue.Join(Environment.NewLine, errors);
                return;
            }
            var submission = new TextAttachmentSend(channelId, content, replyTarget?.Message.MessageId,
                attachments, _fileTransfers, _coordinator.PublishPreparedMessageAsync,
                exception => _logger.WriteSafeFailure(exception, "AttachmentMessageSend"));
            _coordinator.TrackAttachmentSend(submission);
            var row = new Models.Chat.ChatAttachmentOutgoingItem(submission, _lifetimeToken);
            row.StateChanged += RefreshAttachmentSends;
            _attachmentSends.Add(row);
            RefreshAttachmentSends();
            Draft = string.Empty;
            ReplyTarget = null;
            DraftAttachments.Clear();
            Composer.AttachmentSelection = null;
            AttachmentErrorText = string.Empty;
            _ = row.StartAsync();
        }
        catch (OperationCanceledException) when (preparation.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (IsCurrent())
                AttachmentErrorText = FileTransferErrorText.Describe(exception) ??
                                      TextValue.Resource("UiCouldNotReadTheServerFilePolicyRetry");
        }
        finally
        {
            _attachmentSubmissionPending = false;
            SendCommand.NotifyCanExecuteChanged();
        }
    }
}
