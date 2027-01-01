using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Owns scoped poll drafts and personalized pinned-message snapshots for the selected text channel.</summary>
public sealed partial class TextChatViewModel
{
    private readonly MessagePollSession _polls;
    private Guid? _chatFeaturesChannel;
    private readonly PinnedMessageSession _pinRefresh;
    private readonly PollDraftStore _pollDrafts = new();
    private PollDraftState? _activePollState;
    private Guid? _activePollChannel;
    private PinnedMessageSnapshot Pins => _pinRefresh.Snapshot;
    private bool _chatFeatureCanCompose;

    internal bool IsArchivedFeatureMessage(Guid channelId) =>
        SelectedSummary is { Type: ChannelType.Text, IsArchived: true } channel && channel.Id == channelId ||
        IsArchivedForumMessage(channelId);

    private void RefreshFeatureMutationPermissions()
    {
        foreach (var message in Messages) message.PollCard?.RefreshPermissions();
        PinsPanel?.RefreshPermissions();
    }

    internal bool IsMessagePinned(Guid messageId)
    {
        return Pins.Contains(messageId);
    }

    [ObservableProperty] public partial PollDraftItem? PollDraft { get; private set; }
    public bool CanCreatePoll => CanCompose && Permissions.HasFlag(ChannelPermission.CreatePolls);
    public bool HasOpenPollChanges => PollDraft?.HasChanges == true;
    public TextValue PollComposerLabel => TextValue.Resource(
        SelectedSummary is { } channel && _pollDrafts.TryGet(channel.Id, out _) ? "PollContinueTitle" : "PollCreate");
    public bool HasComposerActions => CanAttachFiles || CanCreatePoll || CanRecordVoiceMessage || CanUseBotCommands;
    public PinnedMessagesViewModel? PinsPanel { get; private set; }
    public bool IsPinsOpen => PinsPanel?.IsOpen == true;
    public int PinnedMessageCount => Pins.Count;
    public TextValue PinsTitle => TextValue.Format(TextValue.Resource("PinsTitle"), PinnedMessageCount, 10);
    public bool HasPins => PinnedMessageCount > 0;

    internal void MovePollOption(PollDraftItem draft, PollDraftOptionItem option, int destination)
    {
        if (IsCreatingPoll || !CanCreatePoll || !ReferenceEquals(PollDraft, draft)) return;
        draft.MoveOption(option, destination);
    }

    internal void MovePollOptionByOffset(PollDraftOptionItem option, int offset)
    {
        if (IsCreatingPoll || !CanCreatePoll) return;
        PollDraft?.MoveOptionByOffset(option, offset);
    }

    [ObservableProperty] public partial bool IsPollComposerOpen { get; private set; }
    [ObservableProperty] public partial bool IsCreatingPoll { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPollError))]
    public partial TextValue PollErrorText { get; private set; } = string.Empty;
    public bool HasPollError => !TextValue.IsEmpty(PollErrorText);

    partial void OnPollDraftChanged(PollDraftItem? oldValue, PollDraftItem? newValue)
    {
        if (oldValue is not null) oldValue.PropertyChanged -= OnPollFieldChanged;
        if (newValue is not null) newValue.PropertyChanged += OnPollFieldChanged;
        OnPropertyChanged(nameof(HasOpenPollChanges));
    }

    private void OnPollFieldChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (HasPollError) PollErrorText = string.Empty;
        if (_activePollState is not { } state || _activePollChannel is not { } channel ||
            !ReferenceEquals(sender, state.Draft)) return;
        state.MarkChanged();
        if (state.Draft.HasChanges) _pollDrafts.Save(channel, state);
        else if (_pollDrafts.IsCurrent(channel, state)) _pollDrafts.Remove(channel, out _);
        OnPropertyChanged(nameof(HasOpenPollChanges));
        OnPropertyChanged(nameof(PollComposerLabel));
    }

    public TextChatViewModel? FeatureComposerContent => IsPollComposerOpen || ShowVoiceComposer ? this : null;

    private void InitializeChatFeatures()
    {
        _pinRefresh.Updated += ApplyPinnedMessages;
        _coordinator.PinsChanged += OnPinsChanged;
        _coordinator.MessageContentChanged += OnMessageContentChanged;
    }

    private void ClearPinnedMessages()
    {
        ResetPinnedMessageState();
        OnPropertyChanged(nameof(PinsPanel));
        OnPropertyChanged(nameof(IsPinsOpen));
        RefreshPinnedMessageCount();
    }

    private void ResetPinnedMessageState()
    {
        _pinRefresh.Reset();
        if (PinsPanel is not null)
        {
            PinsPanel.PropertyChanged -= OnPinsPanelPropertyChanged;
            PinsPanel.SetPins(Pins.Messages);
        }

        PinsPanel = null;
    }

    private void RefreshExtendedChatActions()
    {
        RefreshBotAvailabilityDemand();
        OnPropertyChanged(nameof(CanCreatePoll));
        OnPropertyChanged(nameof(CanUseBotCommands));
        OnPropertyChanged(nameof(HasComposerActions));
        if (!CanUseBotCommands && (_botCommandChannel is not null || Composer.TransientAttachmentChannel is not null ||
                                   BotAttempts.Values.Any(attempt => attempt.Row.BotInputSession is not null)))
            ResetBotCommandScope();
        RefreshVoiceMessagePermissions();
        if (_chatFeatureCanCompose != CanCompose)
        {
            _chatFeatureCanCompose = CanCompose;
            foreach (var message in Messages) message.PollCard?.RefreshPermissions();
        }

        PinsPanel?.RefreshPermissions();

        if (_chatFeaturesChannel == SelectedSummary?.Id) return;
        _chatFeaturesChannel = SelectedSummary?.Id;
        ResetPinnedMessageState();
        IsPollComposerOpen = false;
        PollDraft = null;
        _activePollState = null;
        _activePollChannel = null;
        OnPropertyChanged(nameof(PollComposerLabel));
        PollErrorText = string.Empty;
        OnPropertyChanged(nameof(PinsPanel));
        OnPropertyChanged(nameof(IsPinsOpen));
        RefreshPinnedMessageCount();
        if (_chatFeaturesChannel is { } id && SelectedSummary is { CanRead: true }) OnPinsChanged(_coordinator, id);
    }

    [RelayCommand]
    private void OpenPollComposer()
    {
        if (!CanCreatePoll || IsCreatingPoll || SelectedSummary is not { } channel) return;
        if (IsPollComposerOpen)
        {
            IsPollComposerOpen = false;
            return;
        }
        EnsurePollDraft(channel.Id);
        IsPollComposerOpen = true;
        PollErrorText = string.Empty;
    }

    [RelayCommand]
    private void CancelPollComposer()
    {
        if (!IsCreatingPoll) IsPollComposerOpen = false;
    }

    [RelayCommand]
    [Client.Core.ClientOperation("poll.create")]
    private async Task CreatePollAsync()
    {
        if (IsPollDraftDiscardRequested || !CanCreatePoll || IsCreatingPoll || SelectedSummary is not { } channel) return;
        var token = FeatureLoadToken;
        IsCreatingPoll = true;
        PollErrorText = string.Empty;
        try
        {
            var state = EnsurePollDraft(channel.Id);
            var request = state.Prepare(ReplyTarget?.Message.MessageId, _replySelectionVersion);
            var revision = state.Revision;
            var result = await _apis.Text.CreatePollAsync(ServerAddress, _featureAccessToken, request, token);
            _coordinator.MergeMessageSnapshot(result.Message);
            if (!_pollDrafts.IsCurrent(channel.Id, state) || state.Revision != revision) return;
            _pollDrafts.Remove(channel.Id, out _);
            if (SelectedSummary?.Id == channel.Id && ReferenceEquals(PollDraft, state.Draft))
            {
                IsPollComposerOpen = false;
                PollDraft = null;
                _activePollState = null;
                _activePollChannel = null;
                OnPropertyChanged(nameof(PollComposerLabel));
                if (!token.IsCancellationRequested && _replySelectionVersion == state.ReplySelectionVersion &&
                    ReplyTarget?.Message.MessageId == request.ReplyToMessageId)
                    ReplyTarget = null;
                RefreshMessages();
            }
        }
        catch (PollDraftValidationException exception)
        {
            PollErrorText = PollDraft?.HasFieldErrors == true
                ? string.Empty
                : TextValue.Resource(exception.ResourceKey);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (SelectedSummary?.Id == channel.Id)
                PollErrorText = TextValue.Resource(exception is AppApiException { ServerCode: ApiErrorCodes.Forbidden }
                    ? "PollCreateDenied"
                    : "PollCreateFailed");
        }
        finally
        {
            IsCreatingPoll = false;
        }
    }

    [Client.Core.ClientOperation("poll.vote")]
    internal Task<PollDto?> VotePollAsync(ChatMessageItem message, IReadOnlyList<Guid> choices, long version) =>
        CanCompose ? _polls.VoteAsync(message, choices, version) : Task.FromResult<PollDto?>(null);

    [Client.Core.ClientOperation("poll.close")]
    internal Task<PollDto?> ClosePollAsync(ChatMessageItem message) =>
        IsCurrentFeatureMessage(message) && !IsArchivedFeatureMessage(message.Message.ChannelId)
            ? _polls.CloseAsync(message)
            : Task.FromResult<PollDto?>(null);

    internal async Task RefreshPollAsync(ChatMessageItem message)
    {
        try { await _polls.RefreshAsync(message); }
        catch (OperationCanceledException) { }
        catch (Exception exception) { ShowActionError(exception, channelId: message.Message.ChannelId); }
    }

    internal Task<PollVotersResponse?> GetPollVotersAsync(ChatMessageItem message, Guid optionId, int offset) =>
        _polls.VotersAsync(message, optionId, offset);

    private bool IsCurrentFeatureMessage(ChatMessageItem message)
    {
        return !_lifetimeToken.IsCancellationRequested &&
               SelectedSummary is { CanRead: true } channel &&
               channel.Id == message.Message.ChannelId &&
               _coordinator.IsChannelReadable(channel.Id) &&
               Messages.Contains(message) && !message.IsDeleted;
    }

    [RelayCommand]
    private void TogglePins()
    {
        if (PinsPanel is null)
        {
            PinsPanel = new PinnedMessagesViewModel(NavigateToPinAsync, RemovePinAsync, CanUnpinPins, ClosePinsPanel,
                _lifetimeToken);
            PinsPanel.PropertyChanged += OnPinsPanelPropertyChanged;
            OnPropertyChanged(nameof(PinsPanel));
        }

        if (PinsPanel.IsOpen)
        {
            ClosePinsPanel();
        }
        else
        {
            PinsPanel.Show(Pins.Messages);
            PinsPanel.SetLoading(_pinRefresh.IsLoading);
            if (SelectedSummary is { } channel) OnPinsChanged(_coordinator, channel.Id);
        }
    }

    private void ClosePinsPanel() => PinsPanel?.Hide();

    private void OnPinsPanelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(PinnedMessagesViewModel.IsOpen)) return;
        OnPropertyChanged(nameof(IsPinsOpen));
    }

    private bool CanUnpinPins()
    {
        return SelectedSummary is { CanRead: true } channel && !IsArchivedFeatureMessage(channel.Id) &&
               Permissions.HasFlag(ChannelPermission.ManagePinnedMessages);
    }

    private PollDraftState EnsurePollDraft(Guid channelId)
    {
        if (_activePollChannel == channelId && _activePollState is { } active) return active;
        var state = _pollDrafts.TryGet(channelId, out var saved) ? saved : new PollDraftState(channelId);
        _activePollChannel = channelId;
        _activePollState = state;
        PollDraft = state.Draft;
        return state;
    }

    private void RefreshPinnedMessageCount()
    {
        OnPropertyChanged(nameof(PinnedMessageCount));
        OnPropertyChanged(nameof(PinsTitle));
        OnPropertyChanged(nameof(HasPins));
    }

    private void OnPinsChanged(TextChannelCoordinator coordinator, Guid channelId) =>
        QueuePinsRefresh(channelId, null);

    private void OnMessageContentChanged(TextChannelCoordinator coordinator, MessageDto message) =>
        QueuePinsRefresh(message.ChannelId, message);

    private void QueuePinsRefresh(Guid channelId, MessageDto? changed)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_pinRefresh.Queue(channelId, changed, IsPinsOpen) && !FeatureLoadToken.IsCancellationRequested)
                StartBackgroundOperation(() => LoadPinsAsync(channelId));
        });
    }

    private void ApplyPinnedMessages()
    {
        PinsPanel?.SetPins(Pins.Messages);
        foreach (var message in Messages) message.SetPinned(IsMessagePinned(message.Message.MessageId));
        RefreshPinnedMessageCount();
    }

    [Client.Core.ClientOperation("text.pins")]
    private async Task LoadPinsAsync(Guid channelId)
    {
        PinsPanel?.SetLoading(true);
        try { await _pinRefresh.RefreshAsync(channelId, FeatureLoadToken); }
        catch (Exception exception)
        {
            if (SelectedSummary?.Id == channelId && IsPinsOpen) ShowActionError(exception, channelId: channelId);
        }
        finally
        {
            PinsPanel?.SetLoading(false);
            if (_pinRefresh.IsDirty && !_lifetimeToken.IsCancellationRequested &&
                !FeatureLoadToken.IsCancellationRequested && SelectedSummary is { } selected)
                QueuePinsRefresh(selected.Id, null);
        }
    }

    internal async Task ToggleMessagePinAsync(ChatMessageItem item)
    {
        if (!IsCurrentFeatureMessage(item) || !item.CanManagePin || item.IsBusy) return;
        var channel = item.Message.ChannelId;
        item.SetBusy(true);
        var token = FeatureLoadToken;
        try
        {
            await _apis.Text.SetPinAsync(ServerAddress, _featureAccessToken, channel,
                item.Message.MessageId, new SetMessagePinRequest(Guid.NewGuid(), !item.IsPinned), token);
            if (token.IsCancellationRequested || SelectedSummary?.Id != channel) return;
            // A mutation response may precede a newer PinsChanged event. Reconcile through the single reader.
            OnPinsChanged(_coordinator, channel);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowActionError(exception, channelId: channel);
        }
        finally
        {
            item.SetBusy(false);
        }
    }

    private async Task NavigateToPinAsync(PinnedMessageDto pin, CancellationToken panelToken)
    {
        if (panelToken.IsCancellationRequested || PinsPanel?.IsOpen != true ||
            SelectedSummary?.Id != pin.Message.ChannelId ||
            !_coordinator.IsChannelReadable(pin.Message.ChannelId)) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(panelToken, FeatureLoadToken,
            _lifetimeToken);
        var token = linked.Token;
        if (token.IsCancellationRequested) return;
        BeginMessageNavigation(linked);
        try
        {
            var message =
                await _coordinator.LoadMessageContextAsync(pin.Message.ChannelId, pin.Message.MessageId, token);
            if (token.IsCancellationRequested || PinsPanel?.IsOpen != true ||
                SelectedSummary?.Id != pin.Message.ChannelId ||
                !_coordinator.IsChannelReadable(pin.Message.ChannelId) ||
                message is null || message.IsDeleted) return;
            RefreshMessages();
            SetLocatedMessage(message.MessageId);
            ClosePinsPanel();
            NotifyMessageNavigation(message.MessageId);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (!token.IsCancellationRequested) ShowActionError(exception, channelId: pin.Message.ChannelId);
        }
        finally
        {
            EndMessageNavigation(linked);
        }
    }

    private async Task RemovePinAsync(PinnedMessageDto pin)
    {
        if (SelectedSummary?.Id != pin.Message.ChannelId ||
            !_coordinator.IsChannelReadable(pin.Message.ChannelId) ||
            !CanUnpinPins()) return;
        try
        {
            await _apis.Text.SetPinAsync(ServerAddress, _featureAccessToken, pin.Message.ChannelId,
                pin.Message.MessageId, new SetMessagePinRequest(Guid.NewGuid(), false), FeatureLoadToken);
            OnPinsChanged(_coordinator, pin.Message.ChannelId);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            ShowActionError(exception, channelId: pin.Message.ChannelId);
        }
    }
}
