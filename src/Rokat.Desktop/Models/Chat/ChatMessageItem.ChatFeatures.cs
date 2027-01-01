using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Adds poll, pin and voice presentation to the existing message container without duplicating message identity.</summary>
public sealed partial class ChatMessageItem
{
    private ViewModels.Chat.TextChatViewModel? _chatFeatureOwner;
    private PollDto? _pollSource;
    private FeaturePresentation? _featurePresentation;
    [ObservableProperty] public partial PollCardItem? PollCard { get; private set; }
    [ObservableProperty] public partial bool IsPinned { get; private set; }
    [ObservableProperty] public partial bool IsLocated { get; set; }
    public bool IsPoll => !IsDeleted && Message.Kind == MessageKind.Poll;
    public bool IsVoiceMessage => !IsDeleted && Message.Kind == MessageKind.Voice;
    public ChatMessageItem? VoiceMessageContent => IsVoiceMessage ? this : null;
    public bool ShowOrdinaryAttachments => !IsBotPrivateMessage && !IsVoiceMessage && !IsEditing;
    public FileAttachmentDto? VoiceAttachment => IsVoiceMessage && Attachments is [var first, ..] ? first : null;

    public bool CanManagePin => !IsTransientBot && !IsOutgoing && !IsDeleted && !Archived &&
                                _chatFeatureOwner?.IsForumMessageContentReadOnly(Message.ChannelId) != true &&
                                Permissions.HasFlag(ChannelPermission.ManagePinnedMessages);
    public bool IsPinActionElevated =>
        _chatFeatureOwner?.IsChannelPermissionElevated(Message.ChannelId, ChannelPermission.ManagePinnedMessages) ?? true;

    public TextValue PinActionText => TextValue.Resource(IsPinned ? "MessageUnpin" : "MessagePin");

    public TextValue VoiceLabel => Message.Voice is { } voice
        ? TextValue.Format(TextValue.Resource("VoiceMessageDuration"),
            TimeSpan.FromMilliseconds(voice.DurationMilliseconds).ToString(@"m\:ss"))
        : TextValue.Resource("VoiceMessageLabel");

    internal void ConfigureChatFeatures(ViewModels.Chat.TextChatViewModel owner)
    {
        if (ReferenceEquals(_chatFeatureOwner, owner)) return;
        _chatFeatureOwner = owner;
        SetPinned(owner.IsMessagePinned(Message.MessageId));
        RefreshChatFeatureContent();
    }

    internal void SetPinned(bool value)
    {
        if (IsPinned == value) return;
        IsPinned = value;
        OnPropertyChanged(nameof(PinActionText));
    }

    private void RefreshChatFeatureContent()
    {
        OnPropertyChanged(nameof(HasAutoModLink));
        OnPropertyChanged(nameof(CanAddAutoModWord));
        NotifyMessageMenuActions();
        if (_chatFeatureOwner is { } featureOwner) SetPinned(featureOwner.IsMessagePinned(Message.MessageId));
        if (Message.Poll is { } poll && IsPoll && _chatFeatureOwner is { } owner)
        {
            if (PollCard is null) PollCard = new PollCardItem(poll, this, owner);
            else if (!ReferenceEquals(_pollSource, poll)) PollCard.Apply(poll);
            _pollSource = poll;
            PollCard.RefreshPermissions();
        }
        else if (PollCard is not null)
        {
            PollCard = null;
            _pollSource = null;
        }

        var current = new FeaturePresentation(IsPoll, IsVoiceMessage, CanManagePin,
            Message.Voice?.DurationMilliseconds, VoiceAttachment);
        var previous = _featurePresentation;
        _featurePresentation = current;
        if (previous?.IsPoll != current.IsPoll) OnPropertyChanged(nameof(IsPoll));
        if (previous?.IsVoiceMessage != current.IsVoiceMessage)
        {
            OnPropertyChanged(nameof(IsVoiceMessage));
            OnPropertyChanged(nameof(VoiceMessageContent));
            OnPropertyChanged(nameof(ShowOrdinaryAttachments));
        }

        if (previous?.CanManagePin != current.CanManagePin)
        {
            OnPropertyChanged(nameof(CanManagePin));
            PinCommand.NotifyCanExecuteChanged();
        }

        if (previous is null || previous.Value.DurationMilliseconds != current.DurationMilliseconds)
            OnPropertyChanged(nameof(VoiceLabel));
        if (previous is null || !Equals(previous.Value.VoiceAttachment, current.VoiceAttachment))
            OnPropertyChanged(nameof(VoiceAttachment));
    }

    private readonly record struct FeaturePresentation(
        bool IsPoll,
        bool IsVoiceMessage,
        bool CanManagePin,
        int? DurationMilliseconds,
        FileAttachmentDto? VoiceAttachment);

    [RelayCommand(CanExecute = nameof(CanExecutePin))]
    private Task PinAsync()
    {
        return _chatFeatureOwner?.ToggleMessagePinAsync(this) ?? Task.CompletedTask;
    }

    private bool CanExecutePin()
    {
        return CanManagePin && !IsBusy;
    }
}
