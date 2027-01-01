using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Retains one message container as a local send becomes confirmed or fails.</summary>
public sealed partial class ChatMessageItem
{
    private TextOutgoingItem? _outgoing;
    private Action<ChatMessageItem>? _retrySend;
    private Action<ChatMessageItem>? _discardSend;

    public bool IsOutgoing => _outgoing is not null;
    public bool HasSendError => _outgoing?.State == TextOutgoingState.Failed;
    public object SendErrorEventKey { get; private set; } = new();

    public TextValue SendStatusText =>
        _outgoing is { } outgoing ? TextValue.Resource("Outgoing" + outgoing.State) : string.Empty;

    public TextValue SendErrorText => !HasSendError
        ? string.Empty
        : _outgoing?.FailureCode is ApiErrorCodes.AutoModBlocked or ApiErrorCodes.MemberTimedOut
            or ApiErrorCodes.AutoModUnavailable
            ? ModerationFeedback.ForException(new AppApiException(AppApiError.RequestFailed, _outgoing.FailureCode,
                    publicExplanation: _outgoing.FailureExplanation, restrictedUntil: _outgoing.RestrictedUntil),
                "UiActionFailed")
            : TextValue.Resource(_outgoing?.FailureCode switch
            {
                ApiErrorCodes.Forbidden => "ChannelActionForbidden",
                ApiErrorCodes.Conflict => "ChannelActionConflict",
                _ => "UiActionFailed"
            });

    public TextValue RetrySendText =>
        _outgoing?.FailureCode is ApiErrorCodes.AutoModBlocked or ApiErrorCodes.MemberTimedOut
        && (_outgoing.AttachmentIds?.Count ?? 0) == 0
            ? TextValue.Resource("AutoModReturnToDraft")
            : TextValue.Resource("UiRetrySending");

    internal bool NeedsModerationRevision =>
        _outgoing?.FailureCode is ApiErrorCodes.AutoModBlocked or ApiErrorCodes.MemberTimedOut
        && (_outgoing.AttachmentIds?.Count ?? 0) == 0;

    internal void SetOutgoing(TextOutgoingItem? outgoing, Action<ChatMessageItem> retry,
        Action<ChatMessageItem> discard)
    {
        if (Equals(_outgoing, outgoing)) return;
        if (outgoing?.State == TextOutgoingState.Failed && _outgoing?.State != TextOutgoingState.Failed)
            SendErrorEventKey = new object();
        _outgoing = outgoing;
        _retrySend = retry;
        _discardSend = discard;
        foreach (var property in new[]
                 {
                     nameof(IsOutgoing), nameof(HasSendError), nameof(SendStatusText), nameof(SendErrorText),
                     nameof(SendErrorEventKey),
                     nameof(CanEdit), nameof(CanDelete), nameof(CanReply), nameof(CanReact), nameof(RetrySendText)
                 }) OnPropertyChanged(property);
        RetrySendCommand.NotifyCanExecuteChanged();
        DiscardSendCommand.NotifyCanExecuteChanged();
        BeginEditCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        ReplyCommand.NotifyCanExecuteChanged();
        NotifyReactionCommands();
        RefreshChatFeatureContent();
    }

    private bool CanRetrySend => HasSendError && _chatFeatureOwner?.IsArchivedForumMessage(Message.ChannelId) != true;

    [RelayCommand(CanExecute = nameof(CanRetrySend))]
    private void RetrySend()
    {
        if (CanRetrySend) _retrySend?.Invoke(this);
    }

    [RelayCommand(CanExecute = nameof(HasSendError))]
    private void DiscardSend()
    {
        _discardSend?.Invoke(this);
    }
}
