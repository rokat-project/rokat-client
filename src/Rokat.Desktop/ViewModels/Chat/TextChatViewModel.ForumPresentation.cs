using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Explains forum access and keeps draft and editor actions usable when rights or timeout state change.</summary>
public sealed partial class TextChatViewModel
{
    private (Guid Topic, bool Archived, bool ReadOnly, bool CanReply)? _forumMessageAccess;
    private bool HasForumCreateAccess => IsForumList && !IsMemberTimedOut &&
                                         SelectedSummary is { IsArchived: false, CanRead: true } forum &&
                                         forum.Permissions.HasFlag(ChannelPermission.CreateForumPosts);

    private bool IsForumParentArchived => IsForumTopic && _selectedForumPost is { } post &&
                                          Channels.FirstOrDefault(x => x.Summary.Id == post.ForumId)?.Summary
                                              .IsArchived == true;

    public bool IsForumListContentVisible => !IsForumComposerOpen && !IsForumSettingsOpen;
    public bool ShowForumEmpty => IsForumListContentVisible && !IsForumLoading && !IsForumListLoadFailed &&
                                  !HasForumPosts && !HasMoreForumPosts;

    public bool HasForumFilter => !string.IsNullOrWhiteSpace(_appliedForumSearch) || ForumShowArchived || HasForumTagFilter;
    public TextValue ForumEmptyTitle => TextValue.Resource(HasForumFilter ? "ForumNoMatchingTopics" : "ForumNoTopics");

    public TextValue ForumListAccessText => IsMemberTimedOut ? MemberTimeoutText
        : SelectedSummary?.IsArchived == true ? TextValue.Resource("ForumParentArchived")
        : !HasForumCreateAccess ? TextValue.Resource("ForumCreateDenied") : string.Empty;

    public bool HasForumListAccessText => !TextValue.IsEmpty(ForumListAccessText);
    public bool HasForumTopicStatus => !TextValue.IsEmpty(ForumTopicStatus);
    public IReadOnlyList<string> SelectedForumTags => _selectedForumPost?.Tags ?? [];
    public bool HasSelectedForumTags => SelectedForumTags.Count > 0;

    public bool CanArchiveForumTopic =>
        CanArchiveForumPost && _selectedForumPost is { ArchivedAt: null, Locked: false };

    public bool CanReopenForumTopic => CanArchiveForumPost && _selectedForumPost is { } post &&
                                       (post.ArchivedAt.HasValue || post.Locked);

    public bool IsForumTopicArchived => _selectedForumPost?.ArchivedAt is not null;
    public bool ShowRestoreForumTopic => IsForumTopicArchived && CanReopenForumTopic;
    public TextValue ForumReopenLabel => TextValue.Resource(_selectedForumPost?.Locked == true
        ? "ForumReopen" : "RestoreChannel");

    public bool CanCloseForumTopic => CanManageForumPost && _selectedForumPost is { Locked: false, ArchivedAt: null };
    public bool CanPinForumPost => CanManageForumPost && _selectedForumPost is { ArchivedAt: null };
    public bool CanDeleteForumPost => HasForumModerationRights && _selectedForumPost is not null;

    public bool HasForumModerationActions => CanManageForumPost || CanDeleteForumPost;

    private bool IsOwnUnlockedForumPost => _selectedForumPost is { Locked: false } post && post.AuthorId == UserId;
    public bool CanEditOwnForumPost => CanEditForumPost && IsOwnUnlockedForumPost;
    public bool CanEditForumPostAsModerator => CanEditForumPost && !IsOwnUnlockedForumPost;
    public bool CanArchiveOwnForumTopic => CanArchiveForumTopic && IsOwnUnlockedForumPost;
    public bool CanArchiveForumTopicAsModerator => CanArchiveForumTopic && !IsOwnUnlockedForumPost;
    public bool CanReopenOwnForumTopic => CanReopenForumTopic && IsOwnUnlockedForumPost;
    public bool CanReopenForumTopicAsModerator => CanReopenForumTopic && !IsOwnUnlockedForumPost;
    public bool IsForumReopenActionElevated => CanReopenForumTopicAsModerator && IsForumManageActionElevated;

    public bool CanOpenForumSettings => CanEditForumSettings && !IsForumLoading && !IsForumBusy &&
                                        _forumSettings?.ForumId == SelectedSummary?.Id;

    public bool CanEditForumSettingsForm => CanEditForumSettings && !IsForumBusy;
    public bool CanEditForumPostForm => CanEditForumPost && !IsForumBusy;
    public int ForumPostTitleLength => ForumPostTitle.Trim().EnumerateRunes().Count();
    public TextValue ForumPostTitleCounter => TextValue.Raw("{0} / 100", ForumPostTitleLength);

    public bool HasForumPostTitleError => ForumPostTitleLength > 100 || ForumPostTitle.Trim().Any(char.IsControl);

    public bool CanSaveForumPost => CanEditForumPostForm && ForumPostTitleLength is >= 1 and <= 100 &&
                                    !HasForumPostTitleError;

    internal bool IsForumMessage(Guid channelId)
    {
        return SelectedSummary is { Type: ChannelType.ForumPost } selected && selected.Id == channelId;
    }

    internal bool IsArchivedForumMessage(Guid channelId) =>
        IsForumMessage(channelId) && (_selectedForumPost?.ArchivedAt.HasValue == true || IsForumParentArchived);

    internal bool IsForumMessageContentReadOnly(Guid channelId)
    {
        return IsForumMessage(channelId) &&
               (_selectedForumPost is null ||
                _selectedForumPost.ArchivedAt.HasValue ||
                _selectedForumPost.Locked || IsForumParentArchived);
    }

    internal bool CanReplyToForumMessage(Guid channelId)
    {
        return !IsForumMessage(channelId) ||
               _selectedForumPost is { ArchivedAt: null } && SelectedSummary is { } selected &&
               CanComposeInChannel(selected) &&
               selected.Permissions.HasFlag(ChannelPermission
                   .SendForumReplies);
    }

    public TextValue ForumPinActionText =>
        TextValue.Resource(_selectedForumPost?.IsPinned == true ? "ForumUnpin" : "ForumPin");

    public int ForumDraftTitleLength => ForumDraftTitle.Trim().EnumerateRunes().Count();
    public TextValue ForumDraftTitleCounter => TextValue.Raw("{0} / 100", ForumDraftTitleLength);
    public int ForumDraftContentLimit => TextCompositionPolicy.MaximumContentLength;

    public TextValue ForumDraftContentCounter =>
        TextValue.Raw("{0} / {1}", ForumDraftContent.Length, ForumDraftContentLimit);

    public bool HasForumTitleError =>
        ForumDraftTitleLength > 100 || ForumDraftTitle.Trim().Any(char.IsControl);

    public bool CanPublishForumDraft => CanCreateForumPost && !IsForumDraftDiscardRequested &&
                                        ForumDraftTitleLength is >= 1 and <= 100 &&
                                        !HasForumTitleError &&
                                        TextCompositionPolicy.CanSubmit(ForumDraftContent, ForumDraftFiles);

    [ObservableProperty] public partial string ForumGuidelinesDraft { get; set; } = string.Empty;

    public IReadOnlyList<ForumArchiveOption> ForumArchiveChoices { get; } =
    [
        new(60, TextValue.Resource("ForumArchiveHour")), new(1440, TextValue.Resource("ForumArchiveDay")),
        new(4320, TextValue.Resource("ForumArchiveThreeDays")), new(10080, TextValue.Resource("ForumArchiveWeek"))
    ];

    public ForumArchiveOption? ForumDefaultArchiveChoice
    {
        get => ForumArchiveChoices.FirstOrDefault(x => x.Minutes == ForumDefaultArchiveMinutes);
        set
        {
            if (value is not null) ForumDefaultArchiveMinutes = value.Minutes;
        }
    }

    partial void OnIsForumComposerOpenChanged(bool value)
    {
        if (!value)
        {
            CancelForumDraftDiscard();
            // Pending drops can open the same draft. Closing it invalidates all of them.
            _forumAttachmentComposerGeneration++;
        }
        OnPropertyChanged(nameof(ForumComposerContent));
        if (value) IsForumSettingsOpen = false;
        OnPropertyChanged(nameof(IsForumListContentVisible));
        NotifyForumListDraft();
        OnPropertyChanged(nameof(ShowForumEmpty));
    }

    partial void OnIsForumSettingsOpenChanged(bool value)
    {
        _forumNavigation.InvalidateEditor();
        OnPropertyChanged(nameof(ForumSettingsContent));
        if (value) IsForumComposerOpen = false;
        OnPropertyChanged(nameof(IsForumListContentVisible));
        NotifyForumListDraft();
        OnPropertyChanged(nameof(ShowForumEmpty));
    }

    private void OnForumSearchQueryChanged()
    {
        RefreshForumCommand.NotifyCanExecuteChanged();
    }

    private void NotifyForumPresentation()
    {
        foreach (var name in new[]
                 {
                     nameof(ForumListAccessText), nameof(HasForumListAccessText),
                     nameof(HasForumTopicStatus), nameof(IsForumTopicArchived), nameof(ShowRestoreForumTopic),
                     nameof(ForumReopenLabel),
                     nameof(SelectedForumTags), nameof(HasSelectedForumTags),
                     nameof(CanPublishForumDraft), nameof(CanArchiveForumTopic), nameof(CanReopenForumTopic),
                     nameof(CanCloseForumTopic), nameof(CanPinForumPost), nameof(CanDeleteForumPost), nameof(ForumPinActionText), nameof(CanEditForumSettingsForm),
                     nameof(CanEditOwnForumPost), nameof(CanEditForumPostAsModerator),
                     nameof(CanArchiveOwnForumTopic), nameof(CanArchiveForumTopicAsModerator),
                     nameof(CanReopenOwnForumTopic), nameof(CanReopenForumTopicAsModerator),
                     nameof(HasForumModerationActions), nameof(IsForumManageActionElevated), nameof(IsForumReopenActionElevated),
                     nameof(IsForumSettingsActionElevated),
                     nameof(CanOpenForumSettings),
                     nameof(CanCompose), nameof(CanAttachFiles), nameof(ComposeStatusText),
                     nameof(CanEditForumPostForm),
                     nameof(CanSaveForumPost), nameof(CanAddForumSuggestedReaction)
                 }) OnPropertyChanged(name);
        if (!CanDeleteForumPost || !MatchesForumDeleteTarget()) IsForumDeleteConfirmationOpen = false;
        if (MessageToDelete is { } item && IsArchivedForumMessage(item.Message.ChannelId))
            CancelMessageDelete();
        (Guid, bool, bool, bool)? access = SelectedSummary is { Type: ChannelType.ForumPost } topic
            ? (topic.Id, IsArchivedForumMessage(topic.Id), IsForumMessageContentReadOnly(topic.Id),
                CanReplyToForumMessage(topic.Id))
            : null;
        if (_forumMessageAccess == access) return;

        _forumMessageAccess = access;
        RefreshFeatureMutationPermissions();
        foreach (var message in Messages) message.RefreshModerationState();
    }

    private void RefreshForumParticipantAvatars()
    {
        foreach (var post in ForumPosts) post.SetProfileSession(ProfileSession);
        ProfileSession?.ReplaceScope("forumParticipants", ForumPosts.SelectMany(post => post.Participants)
            .Select(participant => participant.Reference).DistinctBy(reference => reference.UserId));
    }

    [RelayCommand]
    private void CancelForumComposer()
    {
        IsForumComposerOpen = false;
    }

    [RelayCommand]
    private void CancelForumSettings()
    {
        if (IsForumSettingsOpen) ToggleForumSettings();
    }

    [RelayCommand]
    private void CancelForumPostEditor()
    {
        if (IsForumPostEditorOpen) ToggleForumPostEditor();
    }
}
