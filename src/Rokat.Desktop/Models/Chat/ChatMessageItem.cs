using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Models.Profile;
using Rokat.Desktop.Services.Profiles;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Owns message presentation, safe Markdown text, replies and reaction commands.</summary>
public sealed partial class ChatMessageItem : ObservableObject
{
    private readonly Guid _userId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit), nameof(CanDelete), nameof(IsModeratorDelete), nameof(CanReact),
        nameof(CanReply), nameof(CanUseMarkdown))]
    [NotifyCanExecuteChangedFor(nameof(SaveEditCommand), nameof(DeleteCommand), nameof(BeginEditCommand),
        nameof(ReplyCommand), nameof(RemoveEditAttachmentCommand))]
    public partial ChannelPermission Permissions { get; private set; }

    private readonly Func<ChatMessageItem, Task> _saveEdit;
    private readonly Func<ChatMessageItem, Task> _delete;
    private readonly Action<ChatMessageItem> _beginReply;
    internal Action<ChatMessageItem>? RequestCancelEdit { get; set; }
    private readonly Func<ChatMessageItem, string, Task> _toggleReaction;

    [NotifyCanExecuteChangedFor(nameof(BeginEditCommand), nameof(CancelEditCommand), nameof(SaveEditCommand),
        nameof(DeleteCommand), nameof(RemoveEditAttachmentCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReplyCommand))]
    [ObservableProperty]
    public partial bool IsBusy { get; private set; }

    [ObservableProperty] public partial bool ShowDaySeparator { get; private set; }
    [ObservableProperty] public partial bool ShowUnreadBoundary { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DaySeparatorText))]
    private partial DateOnly DaySeparatorDate { get; set; }

    private ProfileSession? _profileSession;
    private string? _currentAuthorDisplayName;

    public ChatMessageItem(MessageDto message, Guid userId, ChannelPermission permissions, bool archived,
        Func<ChatMessageItem, Task> saveEdit, Func<ChatMessageItem, Task> delete,
        Action<ChatMessageItem> beginReply, Func<ChatMessageItem, string, Task> toggleReaction,
        ProfileSession? profileSession = null)
    {
        Message = message;
        ProfileMentions = ProfileMention.From(message);
        _userId = userId;
        Archived = archived;
        _saveEdit = saveEdit;
        _delete = delete;
        _beginReply = beginReply;
        _toggleReaction = toggleReaction;
        _profileSession = profileSession;
        Avatar = profileSession?.GetAvatar(message.AuthorId) ?? new AvatarImageItem();
        Nickname = profileSession?.GetNickname(message.AuthorId) ?? new Infrastructure.Appearance.RoleNicknameAppearance();

        EditText = message.Content ?? string.Empty;
        Permissions = permissions;
        RefreshReactionItems();
    }

    public MessageDto Message { get; private set; }
    public IReadOnlyList<ProfileMention> ProfileMentions { get; private set; }
    public AvatarImageItem Avatar { get; private set; }
    public Infrastructure.Appearance.RoleNicknameAppearance Nickname { get; private set; }
    public bool Archived { get; }
    public string AuthorDisplayName => Message.Kind == MessageKind.AutoModAlert
        ? Message.AuthorDisplayName
        : _currentAuthorDisplayName ?? Message.AuthorDisplayName;
    public TextValue BotAuthorLabel => Message.IsWebhook ? TextValue.Resource("WebhookBadge")
        : Message.IsBot ? TextValue.Resource("BotBadge") : string.Empty;
    public BotMessageContentDto? BotContent => IsDeleted ? null : Message.BotContent;
    public Guid BotInstallationId => Message.BotInstallationId ?? Guid.Empty;
    public Guid BotSourceId => Message.BotSourceId ?? Guid.Empty;
    public long? BotSourceVersion => Message.BotSourceVersion;
    public string AvatarInitials => DisplayNameInitials.FromDisplayName(AuthorDisplayName);

    public string PlainContent => Message.Kind == MessageKind.AutoModAlert
        ? Strings.Get("AutoModAlertMessage")
        : Message.Content ?? string.Empty;

    public bool UseMarkdown => Message.UseMarkdown;
    public TextValue? DeleteAttachmentsPreview => Attachments.Count == 0 ? null :
        TextValue.Resource("MessageDeleteAttachments", Attachments.Count,
            string.Join(", ", Attachments.Take(2).Select(file => file.FileName)) +
            (Attachments.Count > 2 ? "..." : string.Empty));
    public bool CanUseMarkdown => Permissions.HasFlag(ChannelPermission.UseMarkdown);
    public TextValue EditedLabel => IsEdited ? TextValue.Resource("EditedLabel") : string.Empty;

    public TextValue ReplySummaryText => Message.ReplyPreview is not { } preview
        ? string.Empty
        : preview.IsUnavailable
            ? TextValue.Resource("ReplyUnavailable")
            : preview.IsDeleted
                ? TextValue.Resource("MessageDeleted")
                : TextValue.Format(TextValue.Resource("ReplySummary"),
                    preview.IsWebhook || preview.IsBot
                        ? TextValue.Raw("{0} {1}", preview.AuthorDisplayName ?? TextValue.Resource("UnknownAuthor"),
                            TextValue.Resource(preview.IsWebhook ? "WebhookBadge" : "BotBadge"))
                        : preview.AuthorDisplayName ?? TextValue.Resource("UnknownAuthor"),
                    !string.IsNullOrWhiteSpace(preview.Content)
                        ? preview.Content
                        : string.Join(", ", (preview.Attachments ?? []).Select(file => file.FileName)));

    public FileAttachmentDto? ReplyThumbnail => Message.ReplyPreview is
    { IsDeleted: false, IsUnavailable: false } preview
        ? preview.Attachments?.FirstOrDefault(file => !file.IsUnavailable && AttachmentImageInfo.IsImage(file))
        : null;

    public bool HasReplyThumbnail => ReplyThumbnail is not null;

    public TextValue CreatedAtText
    {
        get
        {
            var local = Message.CreatedAt.ToLocalTime();
            var today = DateTimeOffset.Now.Date;
            if (local.Date == today) return TextValue.Number(local, "HH:mm");
            return local.Date == today.AddDays(-1)
                ? TextValue.Format(TextValue.Resource("YesterdayAt"), TextValue.Number(local, "HH:mm"))
                : TextValue.Date(local, "FullDateTimePattern");
        }
    }

    public TextValue CreatedAtTooltip => TextValue.Date(Message.CreatedAt.ToLocalTime(), "FullDateTimePattern");

    public TextValue DaySeparatorText =>
        TextValue.Date(DaySeparatorDate.ToDateTime(TimeOnly.MinValue), "DaySeparatorPattern");

    public bool IsOwn => Message.AuthorId == _userId;
    public bool IsDeleted => Message.IsDeleted;
    public bool IsEdited => Message is { EditedAt: not null, IsDeleted: false };

    public bool CanEdit => CanEditWith(Permissions);

    private bool CanEditWith(ChannelPermission permissions) =>
        !IsTransientBot && !IsOutgoing && IsOwn && !IsDeleted && Message.Kind == MessageKind.Text && !Archived &&
        _chatFeatureOwner?.IsForumMessageContentReadOnly(Message.ChannelId) != true &&
        permissions.HasFlag(ChannelPermission.ViewChannel) && _chatFeatureOwner?.IsMemberTimedOut != true;

    public bool IsModeratorDelete => !IsTransientBot && _chatFeatureOwner?.IsArchivedForumMessage(Message.ChannelId) != true &&
                                     Permissions.HasFlag(ChannelPermission.ManageMessages) &&
                                     (!IsOwn || Archived || !Permissions.HasFlag(ChannelPermission.ViewChannel));

    public bool CanDelete => !IsTransientBot && !IsOutgoing && !IsDeleted &&
                             _chatFeatureOwner?.IsArchivedForumMessage(Message.ChannelId) != true && (IsModeratorDelete ||
                                                                              (IsOwn && (!Archived ||
                                                                                   _chatFeatureOwner?.IsForumMessage(
                                                                                       Message.ChannelId) == true) &&
                                                                               Permissions.HasFlag(ChannelPermission
                                                                                   .ViewChannel)));

    public bool CanDeleteOwnMessage => CanDelete && !IsModeratorDelete;
    public bool CanDeleteAsModerator => CanDelete && IsModeratorDelete;
    public bool IsModeratorDeleteActionElevated =>
        _chatFeatureOwner?.IsChannelPermissionElevated(Message.ChannelId, ChannelPermission.ManageMessages) ?? true;
    public bool HasMessageContextAdminActions => CanManagePin || CanDeleteAsModerator;
    public bool HasMessageAdminActions => HasMessageContextAdminActions || CanAddAutoModWord;

    public bool CanReply => CanRetainDraftReply && _chatFeatureOwner?.IsMemberTimedOut != true;

    // A temporary timeout prevents sending and choosing new replies, but keeps the draft's destination.
    internal bool CanRetainDraftReply =>
        !IsTransientBot && !IsOutgoing && !IsDeleted &&
        (!Archived || _chatFeatureOwner?.IsForumMessage(Message.ChannelId) == true) &&
        Permissions.HasFlag(ChannelPermission.ViewChannel) &&
        _chatFeatureOwner?.CanReplyToForumMessage(Message.ChannelId) != false;

    public bool CanReact =>
        !IsTransientBot && !IsOutgoing && !IsDeleted && !Archived &&
        _chatFeatureOwner?.IsForumMessageContentReadOnly(Message.ChannelId) != true &&
        Permissions.HasFlag(ChannelPermission.ViewChannel | ChannelPermission.AddReactions) &&
        _chatFeatureOwner?.IsMemberTimedOut != true;

    public bool CanToggleReaction(string emoji)
    {
        return !IsTransientBot && !IsOutgoing && !IsDeleted && !Archived &&
               _chatFeatureOwner
                   ?.IsForumMessageContentReadOnly(Message.ChannelId) != true &&
               _chatFeatureOwner?.IsMemberTimedOut != true &&
               Permissions.HasFlag(ChannelPermission.ViewChannel) &&
               (CanReact || Reactions.Any(reaction =>
                   reaction.Emoji == emoji && reaction.IsMine));
    }

    public bool ShowRenderedContent => !IsEditing && !IsDeleted;

    public ChatMessageItem? RenderedBotContent => ShowRenderedContent && BotContent is not null ? this : null;

    public bool ShowTextContent => ShowRenderedContent && BotContent is null &&
                                   Message.Kind is MessageKind.Text or MessageKind.AutoModAlert;

    public bool ShowRemovedAttachmentNotice => ShowRenderedContent && Message.HasRemovedAttachments;

    public bool HasReplyPreview => Message.ReplyPreview is not null;
    public ChatMessageItem? ReplyPreviewContent => HasReplyPreview ? this : null;

    public bool CanNavigateToReply => Message.ReplyPreview is { IsDeleted: false, IsUnavailable: false } preview &&
                                      preview.MessageId != Guid.Empty;

    public bool HasReactions => Reactions.Count > 0;
    public IReadOnlyList<FileAttachmentDto> Attachments => IsDeleted ? [] : Message.Attachments ?? [];

    public IReadOnlyList<FileAttachmentDto> DisplayAttachments => (FileAttachmentDto[])[.. Attachments.Where(file =>
            !(BotContent?.Cards ?? []).Any(card =>
                card.ImageFileId == file.FileId || card.ThumbnailFileId == file.FileId))];

    public bool HasMultipleAttachments => Attachments.Count > 1;
    public ObservableCollection<ChatReactionItem> Reactions { get; } = [];
    public ObservableCollection<FileAttachmentDto> EditAttachments { get; } = [];
    private long _editVersion;
    private string _editOriginalText = string.Empty;
    internal bool HasEditChanges => IsEditing && (EditText != _editOriginalText || RemovedAttachmentIds.Count != 0);

    public IReadOnlyList<Guid> RemovedAttachmentIds =>
    [
        .. Attachments.Where(attachment => attachment.AttachmentId is { } id &&
                                           EditAttachments.All(current => current.AttachmentId != id))
            .Select(attachment => attachment.AttachmentId!.Value)
    ];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveEditCommand))]
    public partial string EditText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRenderedContent), nameof(ShowTextContent), nameof(RenderedBotContent),
        nameof(EditingContent),
        nameof(ShowOrdinaryAttachments), nameof(ShowRemovedAttachmentNotice))]
    [NotifyCanExecuteChangedFor(nameof(RemoveEditAttachmentCommand))]
    public partial bool IsEditing { get; set; }

    public ChatMessageItem? EditingContent => IsEditing ? this : null;

    [RelayCommand(CanExecute = nameof(CanExecuteBeginEdit))]
    private void BeginEdit()
    {
        if (IsEditing) return;
        RebaseEdit(Message);
        EditText = _editOriginalText;
        EditAttachments.Clear();
        foreach (var attachment in Attachments) EditAttachments.Add(attachment);
        IsEditing = true;
        SaveEditCommand.NotifyCanExecuteChanged();
    }

    internal (long Version, string Text, IReadOnlyList<Guid> RemovedAttachmentIds) CaptureEdit() =>
        (IsEditing ? _editVersion : Message.Version, EditText, RemovedAttachmentIds);

    internal void RebaseEdit(MessageDto saved)
    {
        _editVersion = saved.Version;
        _editOriginalText = saved.Content ?? string.Empty;
    }

    private bool CanExecuteBeginEdit()
    {
        return CanEdit && !IsBusy;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteCancelEdit))]
    private void CancelEdit()
    {
        if (RequestCancelEdit is { } request) request(this);
        else DiscardEdit();
    }

    internal void DiscardEdit()
    {
        IsEditing = false;
        EditText = Message.Content ?? string.Empty;
        EditAttachments.Clear();
    }

    private bool CanExecuteCancelEdit()
    {
        return !IsBusy;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteSaveEdit))]
    private Task SaveEditAsync()
    {
        return _saveEdit(this);
    }

    internal bool CanSaveEdit => CanEdit && !IsBusy &&
                                 EditText.Length <= TextCompositionPolicy.MaximumContentLength &&
                                 (!string.IsNullOrWhiteSpace(EditText) || EditAttachments.Count > 0 ||
                                  RemovedAttachmentIds.Count > 0);

    private bool CanExecuteSaveEdit()
    {
        return CanSaveEdit;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteRemoveEditAttachment))]
    private void RemoveEditAttachment(FileAttachmentDto attachment)
    {
        EditAttachments.Remove(attachment);
        SaveEditCommand.NotifyCanExecuteChanged();
        RemoveEditAttachmentCommand.NotifyCanExecuteChanged();
    }

    private bool CanExecuteRemoveEditAttachment(FileAttachmentDto? attachment)
    {
        return IsEditing && CanEdit && !IsBusy && attachment?.AttachmentId is not null &&
               EditAttachments.Contains(attachment);
    }

    [RelayCommand(CanExecute = nameof(CanExecuteDelete))]
    private Task DeleteAsync()
    {
        return _delete(this);
    }

    private bool CanExecuteDelete()
    {
        return CanDelete && !IsBusy;
    }

    [RelayCommand(CanExecute = nameof(CanExecuteReply))]
    private void Reply()
    {
        _beginReply(this);
    }

    private bool CanExecuteReply()
    {
        return CanReply && !IsBusy;
    }

    internal void UpdateDaySeparator(bool visible, DateOnly date)
    {
        ShowDaySeparator = visible;
        DaySeparatorDate = date;
    }

    internal void SetProfileSession(ProfileSession? session)
    {
        if (ReferenceEquals(_profileSession, session)) return;
        _profileSession = session;
        Avatar = session?.GetAvatar(Message.AuthorId) ?? new AvatarImageItem();
        Nickname = session?.GetNickname(Message.AuthorId) ?? new Infrastructure.Appearance.RoleNicknameAppearance();
        OnPropertyChanged(nameof(Nickname));
        OnPropertyChanged(nameof(Avatar));
    }

    internal Action<ChatMessageItem>? HistoryActivityChanged { private get; init; }

    partial void OnIsEditingChanged(bool value) => HistoryActivityChanged?.Invoke(this);
    partial void OnIsBusyChanged(bool value) => HistoryActivityChanged?.Invoke(this);

    public void SetBusy(bool value)
    {
        if (IsBusy == value) return;
        IsBusy = value;

        NotifyReactionCommands();
        PinCommand.NotifyCanExecuteChanged();
    }

    internal void UpdatePermissions(ChannelPermission permissions)
    {
        Permissions = permissions;
    }

    partial void OnPermissionsChanged(ChannelPermission value)
    {
        if (!CanEditWith(value))
        {
            IsEditing = false;
            EditText = Message.Content ?? string.Empty;
        }

        NotifyReactionCommands();
        RefreshChatFeatureContent();
    }

    internal void SetCurrentAuthorDisplayName(string? displayName)
    {
        if (_currentAuthorDisplayName == displayName) return;
        var previous = AuthorDisplayName;
        _currentAuthorDisplayName = displayName;
        NotifyAuthorDisplayNameChanged(previous);
    }

    private void NotifyAuthorDisplayNameChanged(string previous)
    {
        if (previous == AuthorDisplayName) return;
        OnPropertyChanged(nameof(AuthorDisplayName));
        OnPropertyChanged(nameof(AvatarInitials));
    }

    public void Update(MessageDto message)
    {
        var previous = Message;
        var previousAuthorDisplayName = AuthorDisplayName;
        var contentChanged = !string.Equals(message.Content, Message.Content, StringComparison.Ordinal) ||
                             message.IsDeleted != Message.IsDeleted || message.EditedAt != Message.EditedAt ||
                             message.UseMarkdown != Message.UseMarkdown ||
                             message.BotContent != Message.BotContent ||
                             message.HasRemovedAttachments != Message.HasRemovedAttachments ||
                             !(message.Attachments ?? []).Select(attachment => attachment.AttachmentId)
                                 .SequenceEqual(
                                     (Message.Attachments ?? []).Select(attachment => attachment.AttachmentId));
        if (previous.AuthorDisplayName != message.AuthorDisplayName) _currentAuthorDisplayName = null;
        Message = message;
        if (message.MessageId != previous.MessageId) HistoryActivityChanged?.Invoke(this);
        if (previous.Content != message.Content || previous.IsDeleted != message.IsDeleted ||
            previous.Kind != message.Kind || !SameMentions(previous, message))
        {
            ProfileMentions = ProfileMention.From(message);
            OnPropertyChanged(nameof(ProfileMentions));
        }
        // An optimistic edit and its rollback both keep the original version.
        // The save owner closes the editor on success.
        if (contentChanged && (!IsEditing || message.IsDeleted && !IsBusy))
        {
            EditText = message.Content ?? string.Empty;
            IsEditing = false;
            EditAttachments.Clear();
        }

        OnPropertyChanged(nameof(Message));
        OnPropertyChanged(nameof(BotSourceVersion));
        OnPropertyChanged(nameof(CanCopyMessageLink));
        OnPropertyChanged(nameof(HasMessageActions));
        OnPropertyChanged(nameof(ShowLinkPreviews));
        if (message.IsBot != previous.IsBot || message.IsWebhook != previous.IsWebhook)
            OnPropertyChanged(nameof(BotAuthorLabel));
        if (message.BotContent != previous.BotContent || message.IsDeleted != previous.IsDeleted)
        {
            OnPropertyChanged(nameof(BotContent));
            OnPropertyChanged(nameof(DisplayAttachments));
            if ((message.BotContent is not null && !message.IsDeleted) !=
                (previous.BotContent is not null && !previous.IsDeleted))
                OnPropertyChanged(nameof(RenderedBotContent));
        }

        if (message.BotInstallationId != previous.BotInstallationId) OnPropertyChanged(nameof(BotInstallationId));
        if (message.BotSourceId != previous.BotSourceId) OnPropertyChanged(nameof(BotSourceId));
        if (message.IsDeleted != previous.IsDeleted ||
            !(message.Attachments ?? []).SequenceEqual(previous.Attachments ?? []))
        {
            OnPropertyChanged(nameof(Attachments));
            OnPropertyChanged(nameof(DeleteAttachmentsPreview));
            OnPropertyChanged(nameof(DisplayAttachments));
            OnPropertyChanged(nameof(HasMultipleAttachments));
        }

        if (message.HasRemovedAttachments != previous.HasRemovedAttachments || message.IsDeleted != previous.IsDeleted)
            OnPropertyChanged(nameof(ShowRemovedAttachmentNotice));

        NotifyAuthorDisplayNameChanged(previousAuthorDisplayName);

        if (contentChanged)
        {
            OnPropertyChanged(nameof(PlainContent));
            OnPropertyChanged(nameof(UseMarkdown));
            OnPropertyChanged(nameof(EditedLabel));
            OnPropertyChanged(nameof(IsDeleted));
            OnPropertyChanged(nameof(IsEdited));
            OnPropertyChanged(nameof(CanEdit));
            OnPropertyChanged(nameof(CanDelete));
            OnPropertyChanged(nameof(CanReply));
            OnPropertyChanged(nameof(CanReact));
            OnPropertyChanged(nameof(ShowRenderedContent));
            OnPropertyChanged(nameof(ShowTextContent));
        }

        if (!Equals(message.ReplyPreview, previous.ReplyPreview))
        {
            OnPropertyChanged(nameof(ReplySummaryText));
            OnPropertyChanged(nameof(HasReplyPreview));
            if (message.ReplyPreview is null != previous.ReplyPreview is null)
                OnPropertyChanged(nameof(ReplyPreviewContent));
            OnPropertyChanged(nameof(CanNavigateToReply));
            OnPropertyChanged(nameof(ReplyThumbnail));
            OnPropertyChanged(nameof(HasReplyThumbnail));
        }

        if (message.CreatedAt != previous.CreatedAt)
        {
            OnPropertyChanged(nameof(CreatedAtText));
            OnPropertyChanged(nameof(CreatedAtTooltip));
        }

        if (!ReactionListsEqual(message.Reactions, previous.Reactions)) RefreshReactionItems();
        RefreshChatFeatureContent();
        SaveEditCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        BeginEditCommand.NotifyCanExecuteChanged();
        ReplyCommand.NotifyCanExecuteChanged();
    }

    private static bool SameMentions(MessageDto first, MessageDto second) =>
        ReferenceEquals(first.ProfileMentions, second.ProfileMentions) ||
        (first.ProfileMentions ?? []).SequenceEqual(second.ProfileMentions ?? []);

    public bool NeedsUpdate(MessageDto message)
    {
        return !ReferenceEquals(message, Message) &&
               (message.Version > Message.Version ||
                message.Content != Message.Content ||
                message.IsDeleted != Message.IsDeleted ||
                message.EditedAt != Message.EditedAt ||
                message.MessageId != Message.MessageId ||
                message.Sequence != Message.Sequence ||
                message.AuthorDisplayName != Message.AuthorDisplayName ||
                message.AuthorAvatarVersion != Message.AuthorAvatarVersion ||
                message.Kind != Message.Kind ||
                message.UseMarkdown != Message.UseMarkdown ||
                !SameMentions(Message, message) ||
                message.HasRemovedAttachments != Message.HasRemovedAttachments ||
                message.BotContent != Message.BotContent ||
                !Equals(message.Poll, Message.Poll) ||
                !Equals(message.Voice, Message.Voice) ||
                !(message.Attachments ?? []).SequenceEqual(Message.Attachments ??
                                                           []) ||
                !Equals(message.ReplyPreview, Message.ReplyPreview) ||
                !ReactionListsEqual(message.Reactions, Message.Reactions));
    }

    private static bool ReactionListsEqual(IReadOnlyList<ReactionSummaryDto>? left,
        IReadOnlyList<ReactionSummaryDto>? right)
    {
        return (left ?? []).SequenceEqual(right ?? []);
    }

    private void RefreshReactionItems()
    {
        ReconcileReactionItems(Reactions, Message.Reactions ?? []);
        OnPropertyChanged(nameof(HasReactions));
    }

    private void NotifyReactionCommands()
    {
        foreach (var reaction in Reactions) reaction.NotifyCanExecuteChanged();
    }

    private void ReconcileReactionItems(ObservableCollection<ChatReactionItem> target,
        IEnumerable<ReactionSummaryDto> source)
    {
        var desired = source.ToArray();
        for (var index = 0; index < desired.Length; index++)
        {
            var summary = desired[index];
            if (index < target.Count && target[index].Emoji == summary.Emoji)
            {
                target[index].Update(summary);
                continue;
            }

            var existing = target.Skip(index).FirstOrDefault(item => item.Emoji == summary.Emoji);
            if (existing is not null)
            {
                existing.Update(summary);
                target.Move(target.IndexOf(existing), index);
                continue;
            }

            var emoji = summary.Emoji;
            target.Insert(index,
                new ChatReactionItem(summary, () => CanToggleReaction(emoji), () => _toggleReaction(this, emoji)));
        }

        while (target.Count > desired.Length) target.RemoveAt(target.Count - 1);
    }
}
