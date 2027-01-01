using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Client.Application.DirectMessages;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Presents a local message and its delivery and reaction state.</summary>
public sealed partial class DirectMessageRow : ObservableObject
{
    private DirectChatMessage _message;

    internal DirectMessageRow(DirectMessagesViewModel owner, DirectChatMessage message, string plainText)
    {
        Owner = owner;
        _message = message;
        PlainText = plainText;
        Reactions = CreateReactions(message);
    }

    public DirectMessagesViewModel Owner { get; }
    public DirectMessageAvatar AuthorAvatar => IsOwn ? Owner.OwnAvatar : Owner.PeerAvatar;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReactions))]
    public partial IReadOnlyList<ChatReactionItem> Reactions { get; private set; }
    [ObservableProperty] public partial bool IsLocated { get; internal set; }
    [ObservableProperty] public partial bool ShowDaySeparator { get; internal set; }
    [ObservableProperty] public partial bool ShowUnreadBoundary { get; internal set; }
    [ObservableProperty] public partial bool CanLocateReply { get; private set; }
    [ObservableProperty] public partial TextValue ReplyPreview { get; private set; } = TextValue.Resource("ReplyUnavailable");
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditing), nameof(ShowBody))]
    public partial DirectMessagesViewModel? Editor { get; internal set; }
    public bool IsEditing => Editor is not null;
    public bool ShowBody => !IsEditing && !IsMissedCall;
    public Guid? ReplyTo => _message.ReplyToMessageId;
    public bool HasReply => ReplyTo.HasValue;
    public DateTime Day => _message.CreatedUtc.ToLocalTime().Date;
    public TextValue DaySeparatorText => TextValue.Date(Day, "DaySeparatorPattern");
    public TextValue TimeTooltip => TextValue.Date(_message.CreatedUtc.ToLocalTime(), "FullDateTimePattern");
    public string PlainText { get; private set; }
    public TextValue Author => IsOwn ? TextValue.Resource("UiYou") :
        TextValue.Raw(Owner.Selected?.DisplayName ?? string.Empty);
    public TextValue Summary => CanChange
        ? TextValue.Resource("ReplySummary", Author, PlainText.Replace('\r', ' ').Replace('\n', ' '))
        : TextValue.Resource("ReplyUnavailable");

    internal void UpdateReply(DirectMessageRow? target)
    {
        CanLocateReply = target is { CanChange: true };
        var preview = target?.Summary ?? TextValue.Resource("ReplyUnavailable");
        if (!TextValue.ContentEquals(ReplyPreview, preview)) ReplyPreview = preview;
    }

    private ChatReactionItem[] CreateReactions(DirectChatMessage message) =>
        [.. message.Reactions.Select(item => new ChatReactionItem(item.Emoji, item.Count, item.Selected,
            static () => true, () => Owner.ToggleReactionAsync(this, item.Emoji)))];

    internal void Update(DirectChatMessage next, string plainText)
    {
        var old = _message;
        _message = next;
        PlainText = plainText;
        if (!old.Reactions.SequenceEqual(next.Reactions)) Reactions = CreateReactions(next);
        if (old.Text != next.Text)
        {
            OnPropertyChanged(nameof(Text));
            OnPropertyChanged(nameof(PlainText));
            OnPropertyChanged(nameof(CanChange));
        }
        if (old.Edited != next.Edited) OnPropertyChanged(nameof(Edited));
        if (old.Delivery != next.Delivery || old.ResultUnknown != next.ResultUnknown)
            OnPropertyChanged(nameof(Delivery));
        if (old.Change == next.Change && old.ChangePending == next.ChangePending) return;

        OnPropertyChanged(nameof(ShowDelivery));
        OnPropertyChanged(nameof(HasChangeStatus));
        OnPropertyChanged(nameof(ChangeStatus));
    }

    public Guid Id => _message.Id;
    public bool IsOwn => _message.IsOwn;
    public bool IsMissedCall => _message.IsMissedCall;
    public bool CanChange => !IsMissedCall && _message.Text.Length != 0;
    public bool ShowDelivery => IsOwn && _message.Change is null;
    public bool HasChangeStatus => _message.Change is not null;
    public TextValue ChangeStatus => TextValue.Resource((_message.Change, _message.ChangePending) switch
    {
        (DirectOperationKind.Delete, true) => "DirectDeletePending",
        (_, true) => "DirectChangePending",
        (DirectOperationKind.Delete, _) => "DirectDeleteFailed",
        (DirectOperationKind.Reaction, _) => "DirectReactionFailed",
        _ => "DirectEditFailed"
    });
    public string Text => _message.Text;
    public string Time => _message.CreatedUtc.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.CurrentCulture);
    public bool Edited => _message.Edited;
    public bool HasReactions => _message.Reactions.Count > 0;
    public TextValue Delivery => TextValue.Resource(_message.ResultUnknown ? "DirectMessagesDelivery_Unconfirmed" :
        _message.Delivery switch
        {
            DirectMessageDeliveryStatus.Unknown => "OutgoingSending",
            DirectMessageDeliveryStatus.Expired or DirectMessageDeliveryStatus.Rejected => "DirectMessagesDelivery_Failed",
            _ => $"DirectMessagesDelivery_{_message.Delivery}"
        });
}
