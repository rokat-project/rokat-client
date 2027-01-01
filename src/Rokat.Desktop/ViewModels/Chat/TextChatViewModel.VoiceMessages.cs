using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Files;
using Rokat.Desktop.Services.Preferences;
using Rokat.Media.Audio;
using Rokat.Media.LibVLC;
using Serilog;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Owns recording, room microphone suppression, channel-bound drafts and resumable voice publication.</summary>
public sealed partial class TextChatViewModel
{
    private static readonly SemaphoreSlim VoiceCaptureGate = new(1, 1);
    private readonly VoiceDraftStore _voiceMessageDrafts = new();
    private VoiceMessageRecorder? _voiceMessageRecorder;
    private FileTransferCoordinator? _voiceMessageTransfers;
    private Voice.VoiceViewModel? _voiceMessageRoom;
    private Guid? _recordingChannel;
    private Task? _recordingObserver;
    private CancellationTokenSource? _recordingStartup;
    private bool _discardRecording;
    private readonly VoicePublicationSession _voicePublication = new();
    private VoiceMessageDraft? _shownVoiceDraft;

    public bool CanRecordVoiceMessage => CanCompose && _voiceMessageTransfers is not null &&
                                         Permissions.HasFlag(ChannelPermission.SendVoiceMessages) &&
                                         !IsVoiceRecording && !IsVoiceProcessing && !HasVoiceDraft;

    public bool CanSendVoiceMessage => CanCompose && HasVoiceDraft && !IsSendingVoice &&
                                       Permissions.HasFlag(ChannelPermission.SendVoiceMessages);

    public bool HasVoiceDraft => SelectedSummary is { } channel && _voiceMessageDrafts.ContainsKey(channel.Id);

    public bool ShowVoiceRecording =>
        _recordingChannel == SelectedSummary?.Id && (IsVoiceRecording || IsVoiceProcessing);

    public bool ShowVoiceSending => IsSendingVoice && _voicePublication.Channel == SelectedSummary?.Id;

    public bool ShowVoiceComposer => ShowVoiceRecording || HasVoiceDraft || ShowVoiceSending ||
                                     !TextValue.IsEmpty(VoiceMessageError);

    public bool VoiceDraftAccessAllowed => HasVoiceDraft && !ShowVoiceSending;
    public Func<CancellationToken, Task<Stream>>? VoiceDraftSource { get; private set; }
    public long VoiceDraftSize => _shownVoiceDraft?.Size ?? 0;
    public long VoiceDraftDurationMilliseconds => (long)(_shownVoiceDraft?.Duration.TotalMilliseconds ?? 0);

    public TextValue VoiceDraftLabel => _shownVoiceDraft is { } draft
        ? TextValue.Format(TextValue.Resource("VoiceMessageDuration"),
            draft.Duration.ToString(@"m\:ss"))
        : TextValue.Resource("VoiceMessageLabel");

    public TextValue VoiceRecordingTime => TextValue.Raw("{0} / 3:00",
        (_voiceMessageRecorder?.Elapsed ?? TimeSpan.Zero).ToString(@"m\:ss"));

    [ObservableProperty] public partial double VoiceRecordingLevel { get; private set; }

    [ObservableProperty] public partial bool IsVoiceRecording { get; private set; }
    [ObservableProperty] public partial bool IsVoiceProcessing { get; private set; }
    [ObservableProperty] public partial bool IsSendingVoice { get; private set; }
    [ObservableProperty] public partial double VoiceSendProgress { get; private set; }
    [ObservableProperty] public partial TextValue VoiceMessageError { get; private set; } = string.Empty;

    private void OnVoiceMessageErrorChanged()
    {
        OnPropertyChanged(nameof(ShowVoiceComposer));
        OnPropertyChanged(nameof(FeatureComposerContent));
    }

    [RelayCommand]
    private void DismissVoiceMessageError() => VoiceMessageError = string.Empty;

    internal void SetVoiceMessageRoom(Voice.VoiceViewModel? room)
    {
        _voiceMessageRoom = room;
    }

    private void InitializeVoiceMessages()
    {
        VoiceMessageRecorder.CleanupAbandonedDrafts(
            DesktopDataDirectory.File(Path.Combine("voice-drafts", $"{ContextKey.InstanceId:N}-{UserId:N}")));
        _voiceMessageTransfers = new FileTransferCoordinator(_apis.Files, ServerAddress, FileUploadScope.VoiceMessage,
            _featureAccessToken);
    }

    private void RefreshVoiceMessagePermissions()
    {
        if (IsVoiceDraftDiscardRequested && _voiceDraftDiscardChannel != SelectedSummary?.Id)
            CancelVoiceDraftDiscard();
        if (_recordingChannel is { } recording)
        {
            var channel = _coordinator.Channels.FirstOrDefault(item => item.Id == recording);
            if (channel is not null && !CanPublishVoiceDraft(channel))
            {
                // Stop capturing, but keep a completed recording while the channel remains readable.
                if (!_discardRecording && (_recordingStartup is not null || _voiceMessageRecorder is { IsRecording: true }))
                    StartBackgroundOperation(CancelVoiceRecordingAsync);
            }
            else if (SelectedSummary?.Id != recording)
            {
                if (_recordingStartup is not null) StartBackgroundOperation(CancelVoiceRecordingAsync);
                else if (_voiceMessageRecorder is { IsRecording: true }) StartBackgroundOperation(StopVoiceRecordingAsync);
            }
        }

        if (_voicePublication.Channel is { } publication)
        {
            var channel = _coordinator.Channels.FirstOrDefault(item => item.Id == publication);
            if (channel is not null && !CanPublishVoiceDraft(channel))
                _voicePublication.Cancel();
        }

        foreach (var id in _voiceMessageDrafts.Channels)
            if (!_coordinator.CanRetainChannelDraft(id)) InvalidateVoiceScope(id);

        var draft = SelectedSummary is { } selected && _voiceMessageDrafts.TryGetValue(selected.Id, out var state)
            ? state.Draft
            : null;
        if (!ReferenceEquals(_shownVoiceDraft, draft))
        {
            _shownVoiceDraft = draft;
            VoiceDraftSource = draft is null
                ? null
                : token =>
                {
                    token.ThrowIfCancellationRequested();
                    return Task.FromResult<Stream>(new FileStream(draft.LocalPath, FileMode.Open, FileAccess.Read,
                        FileShare.Read | FileShare.Delete));
                };
            OnPropertyChanged(nameof(VoiceDraftSource));
            OnPropertyChanged(nameof(VoiceDraftSize));
            OnPropertyChanged(nameof(VoiceDraftDurationMilliseconds));
            OnPropertyChanged(nameof(VoiceDraftLabel));
        }

        foreach (var property in new[]
                 {
                     nameof(CanRecordVoiceMessage), nameof(CanSendVoiceMessage), nameof(HasVoiceDraft),
                     nameof(ShowVoiceRecording), nameof(ShowVoiceSending), nameof(ShowVoiceComposer),
                     nameof(FeatureComposerContent),
                     nameof(HasComposerActions), nameof(VoiceDraftAccessAllowed)
                 }) OnPropertyChanged(property);
        RecordVoiceMessageCommand.NotifyCanExecuteChanged();
        SendVoiceMessageCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanRecordVoiceMessage))]
    private async Task RecordVoiceMessageAsync()
    {
        if (!CanRecordVoiceMessage || SelectedSummary is not { } channel ||
            !await VoiceCaptureGate.WaitAsync(0, _lifetimeToken)) return;
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
        _recordingStartup = startup;
        IAsyncDisposable? microphone = null;
        VoiceMessageRecorder? recorder = null;
        var handedOff = false;
        try
        {
            VoiceMessageError = string.Empty;
            FilePlaybackCoordinator.StopActive();
            _recordingChannel = channel.Id;
            _discardRecording = false;
            IsVoiceProcessing = true;
            VoiceRecordingLevel = 0;
            OnPropertyChanged(nameof(VoiceRecordingTime));
            RefreshVoiceMessagePermissions();
            if (_voiceMessageRoom is { } room) microphone = await room.BeginVoiceMessageRecordingAsync(startup.Token);
            startup.Token.ThrowIfCancellationRequested();
            if (SelectedSummary?.Id != channel.Id ||
                !Permissions.HasFlag(ChannelPermission.SendVoiceMessages) ||
                !CanCompose)
                throw new OperationCanceledException();
            var directory =
                DesktopDataDirectory.File(Path.Combine("voice-drafts", $"{ContextKey.InstanceId:N}-{UserId:N}"));
            recorder = new VoiceMessageRecorder(new LibVlcVoiceMessageEncoder(), directory);
            _voiceMessageRecorder = recorder;
            await recorder.StartAsync(_voiceMessageRoom?.VoiceMessageInputId ?? DesktopAudioPreferences.Load().InputId,
                _lifetimeToken);
            if (startup.IsCancellationRequested)
            {
                await recorder.CancelAsync();
                return;
            }

            _recordingStartup = null;
            StartBackgroundOperation(() =>
            {
                // The observer owns both resources once queued, even during shutdown.
                _recordingObserver = Task.Run(() => ObserveVoiceRecordingAsync(recorder, microphone, channel.Id),
                    CancellationToken.None);
                handedOff = true;
                return _recordingObserver;
            });
            if (!handedOff) return;
            IsVoiceProcessing = false;
            IsVoiceRecording = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Log.Logger.WriteSafeFailure(exception, "VoiceMessageRecordStart", channelId: channel.Id);
            VoiceMessageError = TextValue.Resource("VoiceMessageRecordFailed");
        }
        finally
        {
            _recordingStartup = null;
            if (!handedOff)
            {
                if (recorder is not null) await recorder.DisposeAsync();
                if (microphone is not null) await microphone.DisposeAsync();
                _recordingChannel = null;
                _voiceMessageRecorder = null;
                IsVoiceRecording = IsVoiceProcessing = false;
                VoiceCaptureGate.Release();
            }

            RefreshVoiceMessagePermissions();
        }
    }

    private async Task ObserveVoiceRecordingAsync(VoiceMessageRecorder recorder, IAsyncDisposable? microphone,
        Guid channel)
    {
        VoiceMessageDraft? completedDraft = null;
        var failed = false;
        try
        {
            using (var meterLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken))
            {
                var meter = VoiceRecordingMeter.RunAsync(recorder,
                    () => ReferenceEquals(_voiceMessageRecorder, recorder) && IsVoiceRecording,
                    level => VoiceRecordingLevel = level,
                    () => OnPropertyChanged(nameof(VoiceRecordingTime)), meterLifetime.Token);
                try
                {
                    await recorder.CaptureCompleted.ConfigureAwait(false);
                }
                finally
                {
                    await meterLifetime.CancelAsync().ConfigureAwait(false);
                    if (microphone is not null) await microphone.DisposeAsync().ConfigureAwait(false);
                    await meter.ConfigureAwait(false);
                }
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (_lifetimeToken.IsCancellationRequested || !ReferenceEquals(_voiceMessageRecorder, recorder)) return;
                VoiceRecordingLevel = 0;
                OnPropertyChanged(nameof(VoiceRecordingTime));
                IsVoiceRecording = false;
                IsVoiceProcessing = true;
                RefreshVoiceMessagePermissions();
            });
            completedDraft = await recorder.Completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Log.Logger.WriteSafeFailure(exception, "VoiceMessageRecordCapture", channelId: channel);
            failed = true;
        }
        finally
        {
            await recorder.DisposeAsync().ConfigureAwait(false);
            VoiceCaptureGate.Release();
            if (_lifetimeToken.IsCancellationRequested) completedDraft?.Dispose();
            else
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(_voiceMessageRecorder, recorder)) _voiceMessageRecorder = null;
                    CompleteVoiceRecording(channel, completedDraft, failed);
                });
        }
    }

    internal void CompleteVoiceRecording(Guid channel, VoiceMessageDraft? draft, bool failed)
    {
        if (_discardRecording || _lifetimeToken.IsCancellationRequested || !_coordinator.CanRetainChannelDraft(channel))
            draft?.Dispose();
        else if (draft is not null)
            _voiceMessageDrafts.Add(channel, draft);

        if (_lifetimeToken.IsCancellationRequested) return;
        _recordingChannel = null;
        IsVoiceRecording = IsVoiceProcessing = false;
        VoiceRecordingLevel = 0;
        if (failed) VoiceMessageError = TextValue.Resource("VoiceMessageRecordFailed");
        RefreshVoiceMessagePermissions();
    }

    private bool CanPublishVoiceDraft(ChannelSummary channel) =>
        !_coordinator.IsTimedOut && _coordinator.IsChannelReadable(channel.Id) && channel.CanSend &&
        (!channel.IsArchived || channel.Type == ChannelType.ForumPost) &&
        channel.Permissions.HasFlag(ChannelPermission.SendVoiceMessages);

    private void InvalidateVoiceScope(Guid channel)
    {
        if (_voiceDraftDiscardChannel == channel) CancelVoiceDraftDiscard();
        if (_recordingChannel == channel && !_discardRecording)
            StartBackgroundOperation(CancelVoiceRecordingAsync);
        if (_voicePublication.Channel == channel) _voicePublication.Cancel();
        if (!_voiceMessageDrafts.Remove(channel, out var state)) return;
        if (ReferenceEquals(_shownVoiceDraft, state.Draft))
        {
            _shownVoiceDraft = null;
            VoiceDraftSource = null;
            OnPropertyChanged(nameof(VoiceDraftSource));
        }
        var sending = _voicePublication.Channel == channel ? SendVoiceMessageCommand.ExecutionTask : null;
        StartBackgroundOperation(async () =>
        {
            try
            {
                if (sending is not null) await sending;
                if (state.Transfer is { } transfer && _voiceMessageTransfers is { } transfers)
                {
                    if (transfer.State is not (FileTransferState.Completed or FileTransferState.Cancelled))
                        await transfers.CancelAsync(transfer, _lifetimeToken);
                    transfers.ForgetFinished(transfer.TransferId);
                }
            }
            finally { state.Draft.Dispose(); }
        });
    }

    [RelayCommand]
    private async Task StopVoiceRecordingAsync()
    {
        if (_voiceMessageRecorder is not { IsRecording: true } recorder) return;
        try
        {
            await recorder.StopAsync(_lifetimeToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Log.Logger.WriteSafeFailure(exception, "VoiceMessageRecordStop",
                channelId: _recordingChannel);
            VoiceMessageError = TextValue.Resource("VoiceMessageRecordFailed");
        }
    }

    [RelayCommand]
    private async Task CancelVoiceRecordingAsync()
    {
        _discardRecording = true;
        _recordingStartup?.Cancel();
        if (_voiceMessageRecorder is { } recorder) await recorder.CancelAsync();
    }

    [ObservableProperty] public partial bool IsVoiceDraftDiscardRequested { get; private set; }
    private VoiceDraftState? _voiceDraftToDiscard;
    private Guid? _voiceDraftDiscardChannel;

    [RelayCommand]
    private void RequestVoiceDraftDiscard()
    {
        if (SelectedSummary is not { } channel || !_voiceMessageDrafts.TryGetValue(channel.Id, out var state) ||
            ShowVoiceSending) return;
        _voiceDraftToDiscard = state;
        _voiceDraftDiscardChannel = channel.Id;
        IsVoiceDraftDiscardRequested = true;
    }

    [RelayCommand]
    private void CancelVoiceDraftDiscard()
    {
        IsVoiceDraftDiscardRequested = false;
        _voiceDraftToDiscard = null;
        _voiceDraftDiscardChannel = null;
    }

    [RelayCommand]
    private async Task ConfirmVoiceDraftDiscardAsync()
    {
        if (!IsVoiceDraftDiscardRequested || SelectedSummary is not { } channel ||
            _voiceDraftDiscardChannel != channel.Id || !_voiceMessageDrafts.TryGetValue(channel.Id, out var current) ||
            !ReferenceEquals(current, _voiceDraftToDiscard)) return;
        CancelVoiceDraftDiscard();
        if (_voicePublication.Channel == channel.Id)
        {
            await _voicePublication.CancelAsync();
            return;
        }

        if (_voiceMessageDrafts.Remove(channel.Id, out var state))
        {
            _shownVoiceDraft = null;
            VoiceDraftSource = null;
            OnPropertyChanged(nameof(VoiceDraftSource));
            if (state.Transfer is { } transfer && _voiceMessageTransfers is { } transfers)
                try
                {
                    if (transfer.State is not (FileTransferState.Completed or FileTransferState.Cancelled))
                        await transfers.CancelAsync(transfer, _lifetimeToken);
                    transfers.ForgetFinished(transfer.TransferId);
                }
                catch (Exception exception)
                {
                    if (!_lifetimeToken.IsCancellationRequested)
                        Log.Logger.WriteSafeFailure(exception, "VoiceMessageDraftCancel", channelId: channel.Id);
                }

            state.Draft.Dispose();
        }

        VoiceMessageError = string.Empty;
        RefreshVoiceMessagePermissions();
    }

    [RelayCommand(CanExecute = nameof(CanSendVoiceMessage))]
    private async Task SendVoiceMessageAsync()
    {
        if (!CanSendVoiceMessage || SelectedSummary is not { } channel || _voiceMessageTransfers is not { } transfers ||
            !_voiceMessageDrafts.TryGetValue(channel.Id, out var state)) return;
        var reply = ReplyTarget?.Message.MessageId;
        var replyVersion = _replySelectionVersion;
        using var request = _voicePublication.Begin(channel.Id, _lifetimeToken);
        IsSendingVoice = true;
        VoiceMessageError = string.Empty;
        VoiceSendProgress = 0;
        RefreshVoiceMessagePermissions();
        try
        {
            if (state.Transfer?.State != FileTransferState.Completed)
            {
                if (state.Transfer is { State: FileTransferState.Cancelled } expired)
                    transfers.ForgetFinished(expired.TransferId);
                var uploadAttempt = state.Submission.BeginUploadAttempt();
                var progress = new VoiceUploadProgress(state.Submission, uploadAttempt, new Progress<double>(value =>
                {
                    if (_voicePublication.IsCurrent(request) && !request.IsCancellationRequested)
                        VoiceSendProgress = value * 100;
                }));
                var uploaded = await transfers.UploadAsync($"voice-{state.ClientMessageId:N}.ogg",
                    VoiceMessageDraft.ContentType,
                    state.Draft.Size, () => File.OpenRead(state.Draft.LocalPath), channel.Id, progress, request.Token,
                    state.Transfer);
                state.Submission.ObserveTransfer(uploaded, uploadAttempt);
            }

            request.Token.ThrowIfCancellationRequested();
            var current = _coordinator.Channels.FirstOrDefault(item => item.Id == channel.Id);
            if (!CanComposeInChannel(current) ||
                !current.Permissions.HasFlag(ChannelPermission.SendVoiceMessages))
                throw new AppApiException(AppApiError.RequestFailed, ApiErrorCodes.Forbidden);
            var publication = state.BeginPublication(reply, replyVersion);
            await _coordinator.PublishPreparedMessageAsync(publication, request.Token);
            state.Submission.ConfirmPublished();
            transfers.ForgetFinished(state.Transfer!.TransferId);
            if (_voiceMessageDrafts.TryGetValue(channel.Id, out var currentDraft) &&
                ReferenceEquals(currentDraft, state))
                _voiceMessageDrafts.Remove(channel.Id);
            if (ReferenceEquals(_shownVoiceDraft, state.Draft))
            {
                _shownVoiceDraft = null;
                VoiceDraftSource = null;
                OnPropertyChanged(nameof(VoiceDraftSource));
            }

            state.Draft.Dispose();
            if (SelectedSummary?.Id == channel.Id)
            {
                if (_replySelectionVersion == state.ReplySelectionVersion &&
                    ReplyTarget?.Message.MessageId == state.Submission.ReplyToMessageId) ReplyTarget = null;
                RefreshMessages();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            Log.Logger.WriteSafeFailure(exception, "VoiceMessageSend", channelId: channel.Id);
            if (!_lifetimeToken.IsCancellationRequested && SelectedSummary?.Id == channel.Id &&
                _voiceMessageDrafts.TryGetValue(channel.Id, out var currentDraft) &&
                ReferenceEquals(currentDraft, state))
                VoiceMessageError = TextValue.Resource(
                    exception is AppApiException { ServerCode: ApiErrorCodes.Forbidden }
                        ? "VoiceMessageSendDenied"
                        : "VoiceMessageSendFailed");
        }
        finally
        {
            if (_voicePublication.IsCurrent(request))
            {
                _voicePublication.End(request);
                IsSendingVoice = false;
                RefreshVoiceMessagePermissions();
            }
        }
    }

    [RelayCommand]
    private void CancelVoiceSend()
    {
        _voicePublication.Cancel();
    }

    private async Task DisposeVoiceMessagesAsync()
    {
        _discardRecording = true;
        await _voicePublication.CancelAsync();
        if (_voiceMessageRecorder is { } recorder) await recorder.CancelAsync().ConfigureAwait(false);
        if (_recordingObserver is { } observer) await observer.ConfigureAwait(false);
        _voiceMessageDrafts.Clear();
    }
}
