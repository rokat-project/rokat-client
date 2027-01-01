using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Files;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Coordinates the forum list, independent topic drafts, settings and lifecycle actions.</summary>
public sealed partial class TextChatViewModel
{
    private sealed record ForumMassMention(Guid Channel, long Navigation, string Title, string Content,
        FileAttachmentDraft[] Files);
    private ForumMassMention? _forumMassMention;
    private ForumMassMention? _approvedForumMassMention;
    public bool IsForumMassMentionVisible => _forumMassMention is not null;

    private bool MatchesForumMassMention(ForumMassMention snapshot) =>
        SelectedSummary?.Id == snapshot.Channel && _forumNavigation.Version == snapshot.Navigation &&
        ForumDraftTitle == snapshot.Title && ForumDraftContent == snapshot.Content &&
        ForumDraftFiles.SequenceEqual(snapshot.Files) && IsForumComposerOpen;

    [RelayCommand]
    private void CancelForumMassMention()
    {
        _forumMassMention = null;
        _approvedForumMassMention = null;
        OnPropertyChanged(nameof(IsForumMassMentionVisible));
    }

    [RelayCommand]
    private async Task ConfirmForumMassMentionAsync()
    {
        var snapshot = _forumMassMention;
        CancelForumMassMention();
        if (snapshot is null || !MatchesForumMassMention(snapshot)) return;
        _approvedForumMassMention = snapshot;
        try { await CreateForumPostAsync(); }
        finally { _approvedForumMassMention = null; }
    }

    partial void OnForumDraftTitleChanged(string value) => CancelForumMassMention();
    partial void OnForumDraftContentChanged(string value) => CancelForumMassMention();

    private IForumApi _forumApi = null!;
    public ServerEmojiCatalogViewModel ServerEmojis { get; private set; } = null!;
    private readonly ForumDraftStore _forumDrafts = new();
    private Guid? _forumSelection;
    private readonly ForumListSession _forumList = new();
    private CancellationTokenSource? _forumRefreshDelay;
    private bool _restoringForumDraft;
    private bool _applyingForumDefaults;
    private readonly Dictionary<Guid, (int Sort, ForumSortDirection Direction)> _forumSortPreferences = [];
    private Guid? _searchForum;
    private string _appliedForumSearch = string.Empty;
    private readonly ForumTopicSubmissions _forumSubmissions = new();
    private ForumSettingsDto? _forumSettings;
    private ForumPostDto? _selectedForumPost;
    private long? _forumPostEditVersion;
    private readonly ForumNavigationSession _forumNavigation;

    public ObservableCollection<ForumPostItem> ForumPosts { get; } = [];
    public ObservableCollection<FileAttachmentDraft> ForumDraftFiles { get; } = [];
    public bool IsForumList => SelectedSummary?.Type == ChannelType.Forum;
    public bool IsForumTopic => SelectedSummary?.Type == ChannelType.ForumPost;
    public TextChatViewModel? ForumListContent => IsForumList ? this : null;
    public TextChatViewModel? ForumHeaderContent => IsForumTopic ? this : null;
    public TextChatViewModel? ForumComposerContent => IsForumComposerOpen ? this : null;
    public TextChatViewModel? ForumSettingsContent => IsForumSettingsOpen ? this : null;

    public bool CanCreateForumPost => HasForumCreateAccess && !IsForumBusy;

    public bool CanAttachForumFiles =>
        CanCreateForumPost && SelectedSummary!.Permissions.HasFlag(ChannelPermission.AttachFiles);

    public bool CanEditForumSettings => IsForumList && !IsMemberTimedOut &&
                                        SelectedSummary is { CanRead: true } forum &&
                                        (forum.Permissions & (ChannelPermission.ManageChannel |
                                                              ChannelPermission.ManageChannels)) != 0;

    public bool IsForumSettingsActionElevated
    {
        get
        {
            var everyonePermissions = GetEveryoneChannelPermissions(SelectedSummary?.Id ?? Guid.Empty);
            return everyonePermissions is not { } permissions ||
                   !permissions.HasFlag(ChannelPermission.ViewChannel | ChannelPermission.ReadForumHistory) ||
                   (permissions & (ChannelPermission.ManageChannel | ChannelPermission.ManageChannels)) == 0;
        }
    }

    private bool HasForumModerationRights =>
        IsForumTopic && !IsMemberTimedOut &&
        SelectedSummary is { CanRead: true } topic && topic.Permissions.HasFlag(ChannelPermission.ManageForumPosts);

    public bool CanManageForumPost => HasForumModerationRights && !IsForumParentArchived;

    public bool IsForumManageActionElevated =>
        GetEveryoneChannelPermissions(SelectedSummary?.Id ?? Guid.Empty)?.HasFlag(
            ChannelPermission.ViewChannel | ChannelPermission.ReadForumHistory | ChannelPermission.ManageForumPosts) != true;

    private bool CanManageForumTopic => IsForumTopic && SelectedSummary is { CanRead: true } &&
                                    !IsMemberTimedOut && !IsForumParentArchived &&
                                    ((_selectedForumPost?.AuthorId == UserId && !_selectedForumPost.Locked) ||
                                     CanManageForumPost);

    public bool CanEditForumPost => CanManageForumTopic && _selectedForumPost is { ArchivedAt: null };
    public bool CanArchiveForumPost => CanManageForumTopic && (_selectedForumPost?.Locked != true || CanManageForumPost);
    public bool HasMoreForumPosts => _forumList.HasMore;
    public bool HasForumGuidelines => !string.IsNullOrWhiteSpace(ForumGuidelines);
    public bool HasForumPosts => ForumPosts.Count > 0;
    public bool HasForumFiles => ForumDraftFiles.Count > 0;

    public TextValue ForumTopicStatus => IsMemberTimedOut ? MemberTimeoutText
        : IsForumParentArchived ? TextValue.Resource("ForumParentArchived") : _selectedForumPost switch
        {
            { ArchivedAt: not null } => TextValue.Resource("ForumArchivedReplyHint"),
            { Locked: true } when SelectedSummary is { CanSend: true } =>
                TextValue.Resource("ForumLockedModeratorReplyHint"),
            { Locked: true } => TextValue.Resource("ForumLocked"),
            not null when !SelectedSummary!.Permissions.HasFlag(ChannelPermission.SendForumReplies) =>
                TextValue.Resource("ForumReadOnlyReply"),
            _ => string.Empty
        };

    public bool IsForumBusy => _forumNavigation.IsBusy;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowForumEmpty), nameof(CanOpenForumSettings))]
    [NotifyCanExecuteChangedFor(nameof(RefreshForumCommand))]
    public partial bool IsForumLoading { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowForumEmpty))]
    public partial bool IsForumListLoadFailed { get; private set; }
    [ObservableProperty] public partial bool IsForumComposerOpen { get; set; }
    [ObservableProperty] public partial bool IsForumSettingsOpen { get; set; }
    [ObservableProperty] public partial bool IsForumPostEditorOpen { get; set; }

    partial void OnIsForumPostEditorOpenChanged(bool value) => _forumNavigation.InvalidateEditor();
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ForumDraftTitleLength), nameof(ForumDraftTitleCounter), nameof(HasForumTitleError),
        nameof(CanPublishForumDraft))]
    public partial string ForumDraftTitle { get; set; } = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ForumDraftContentCounter), nameof(CanPublishForumDraft))]
    public partial string ForumDraftContent { get; set; } = string.Empty;
    [ObservableProperty] public partial int ForumSortIndex { get; set; }
    [ObservableProperty] public partial bool ForumShowArchived { get; set; }
    [ObservableProperty] public partial string ForumSearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasForumGuidelines))]
    public partial string ForumGuidelines { get; set; } = string.Empty;

    [ObservableProperty] public partial int ForumDefaultSortIndex { get; set; }
    [ObservableProperty] public partial string ForumDefaultReaction { get; private set; } = string.Empty;
    [ObservableProperty] public partial int ForumDefaultArchiveMinutes { get; set; } = 4320;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ForumPostTitleLength), nameof(ForumPostTitleCounter), nameof(HasForumPostTitleError),
        nameof(CanSaveForumPost))]
    public partial string ForumPostTitle { get; set; } = string.Empty;
    [ObservableProperty] public partial ForumThumbnailChoice? ForumThumbnail { get; set; }
    public ObservableCollection<ForumThumbnailChoice> ForumThumbnails { get; } = [];

    private void InitializeForums()
    {
        _forumNavigation.BusyChanged += OnForumBusyChanged;
        InitializeForumTags();
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(IsMemberTimedOut)) NotifyForumCapabilities();
        };
        _forumApi = _apis.Forums;
        ServerEmojis = new ServerEmojiCatalogViewModel(_apis.Emojis, ServerAddress, () => _featureAccessToken,
            () => AdministrationPermissions.HasFlag(ChannelPermission.ManageServerAppearance));
        _coordinator.ForumChanged += (coordinator, forum, post) => Dispatcher.UIThread.Post(() =>
        {
            if (_lifetimeToken.IsCancellationRequested) return;
            if (IsForumList && SelectedSummary?.Id == forum)
            {
                _forumList.QueueRefresh(forum, post is null);
                ScheduleForumRefresh();
            }
            if (IsForumTopic && post is { } postId && SelectedSummary?.Id == postId)
                _ = ReloadOpenedForumPostAsync(postId);
            if (IsForumTopic && post is null && _selectedForumPost?.ForumId == forum)
                _ = ReloadOpenedForumSettingsAsync(forum);
        });
        ForumDraftFiles.CollectionChanged += (_, _) =>
        {
            if (IsForumMassMentionVisible) CancelForumMassMention();
            SaveForumDraft();
            OnPropertyChanged(nameof(HasForumFiles));
            OnPropertyChanged(nameof(CanPublishForumDraft));
        };
        var hadPosts = HasForumPosts;
        ForumPosts.CollectionChanged += (_, args) =>
        {
            TrackDisplayedForumPosts(args);
            if (hadPosts == HasForumPosts) return;
            hadPosts = HasForumPosts;
            OnPropertyChanged(nameof(HasForumPosts));
            OnPropertyChanged(nameof(ShowForumEmpty));
        };
    }

    private void RefreshForumSelection()
    {
        if (_forumMassMention is { } pending && !MatchesForumMassMention(pending)) CancelForumMassMention();
        if (ForumToDiscard is { } forum && (SelectedSummary?.Id != forum || !SelectedSummary.CanRead))
            CancelForumDraftDiscard();
        if (_forumNavigation.RefreshSelection())
        {
            IsForumListDraftDeleteRequested = false;
            ResetForumPagination();
            _forumList.ClearPending();
            IsForumPostEditorOpen = false;
            IsForumDeleteConfirmationOpen = false;
            IsForumChannelDeleteConfirmationOpen = false;
            _forumPostEditVersion = null;
            ForumThumbnails.Clear();
            if (!IsForumTopic && _selectedForumPost is not null)
            {
                // Selecting a row directly bypasses the Back command. Release the same lease
                // before a subsequent topic can enter the coordinator's navigation gate.
                _selectedForumPost = null;
                StartBackgroundOperation(() => _coordinator.CloseForumPostAsync(_lifetimeToken));
            }
        }

        OnPropertyChanged(nameof(IsForumList));
        OnPropertyChanged(nameof(IsForumTopic));
        OnPropertyChanged(nameof(ForumListContent));
        OnPropertyChanged(nameof(ForumHeaderContent));
        SearchPanel?.RefreshScope();
        NotifyForumCapabilities();
        if (IsForumTopic)
        {
            SaveForumDraft();
            // Returning to the parent must reload counts and activity changed inside the topic.
            _forumSelection = null;
            _forumList.Invalidate();
            IsForumLoading = false;
            return;
        }

        if (SelectedSummary?.Type != ChannelType.Forum || !SelectedSummary.CanRead ||
            !_coordinator.IsChannelReadable(SelectedSummary.Id))
        {
            _forumSelection = null;
            _forumList.Invalidate();
            if (HasForumPosts) ForumPosts.Clear();
            SetForumTagScope(null);
            ForumGuidelines = string.Empty;
            IsForumListLoadFailed = false;
            IsForumLoading = false;
            return;
        }

        if (_forumSelection == SelectedSummary.Id) return;
        _forumSelection = SelectedSummary.Id;
        if (_searchForum != SelectedSummary.Id)
        {
            _searchForum = SelectedSummary.Id;
            _appliedForumSearch = string.Empty;
            ForumSearchQuery = string.Empty;
        }
        IsForumListLoadFailed = false;
        SetForumTagScope(SelectedSummary.Id);
        ForumPosts.Clear();
        _forumSettings = null;
        ForumGuidelines = string.Empty;
        IsForumComposerOpen = false;
        IsForumSettingsOpen = false;
        _restoringForumDraft = true;
        try
        {
            var draft = _forumDrafts.Read(SelectedSummary.Id);
            ForumDraftTitle = draft?.Title ?? string.Empty;
            ForumDraftContent = draft?.Content ?? string.Empty;
            RestoreForumTagDraft(draft?.Tags, draft?.CustomTag);
            ForumDraftFiles.Clear();
            foreach (var file in draft?.Files ?? []) ForumDraftFiles.Add(file);
        }
        finally
        {
            _restoringForumDraft = false;
        }

        NotifyForumListDraft();
        _ = ReloadForumAsync();
    }

    private void NotifyForumCapabilities()
    {
        NotifyForumPresentation();
        foreach (var name in new[]
                 {
                     nameof(CanCreateForumPost), nameof(CanAttachForumFiles), nameof(CanEditForumSettings),
                     nameof(CanManageForumPost), nameof(CanEditForumPost), nameof(CanArchiveForumPost),
                     nameof(ForumTopicStatus), nameof(HasForumSuggestedReaction)
                 })
            OnPropertyChanged(name);
    }

    private void OnForumBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsForumBusy));
        if (value) ErrorText = string.Empty;
        NotifyForumCapabilities();
        if (!value) RefreshPendingForumList();
    }

    private void OnForumSortIndexChanged()
    {
        if (!_applyingForumDefaults)
        {
            _applyingForumDefaults = true;
            try
            {
                ForumDirection = ForumSortDirection.Descending;
            }
            finally
            {
                _applyingForumDefaults = false;
            }

            RememberForumSort();
            if (_forumSelection.HasValue) _ = ReloadForumAsync();
        }

        NotifyForumSorting();
    }

    private void OnForumShowArchivedChanged()
    {
        OnPropertyChanged(nameof(ForumEmptyTitle));
        OnPropertyChanged(nameof(HasForumFilter));
        if (_forumSelection.HasValue) _ = ReloadForumAsync();
    }

    private void SaveForumDraft()
    {
        if (_restoringForumDraft || _forumSelection is not { } id) return;
        if (!HasForumDraftContent)
            _forumDrafts.Remove(id);
        else
            _forumDrafts.Save(id, ForumDraftTitle, ForumDraftContent, ForumDraftFiles,
                ForumDraftTags, ForumCustomTagDraft);
        NotifyForumListDraft();
    }

    private bool CanRefreshForum() => !IsForumLoading || ForumSearchQuery != _appliedForumSearch;

    // Only an explicit search applies the text currently in the input.
    [RelayCommand(CanExecute = nameof(CanRefreshForum), AllowConcurrentExecutions = true)]
    private Task RefreshForumAsync()
    {
        _appliedForumSearch = ForumSearchQuery;
        OnPropertyChanged(nameof(HasForumFilter));
        OnPropertyChanged(nameof(ForumEmptyTitle));
        return ReloadForumAsync();
    }

    private Task ReloadForumAsync()
    {
        _forumList.ClearPending();
        return _forumList.RefreshAsync(this, preservePages: false, reloadSettings: true);
    }

    private void ScheduleForumRefresh()
    {
        if (_forumRefreshDelay is not null) return;
        var delay = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
        _forumRefreshDelay = delay;
        _ = RefreshAfterDelayAsync();
        return;

        async Task RefreshAfterDelayAsync()
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(150), delay.Token);
                if (_forumRefreshDelay != delay) return;
                _forumRefreshDelay = null;
                RefreshPendingForumList();
            }
            catch (OperationCanceledException) when (delay.IsCancellationRequested) { }
            finally
            {
                if (_forumRefreshDelay == delay) _forumRefreshDelay = null;
                delay.Dispose();
            }
        }
    }

    private void RefreshPendingForumList() => _forumList.RefreshPending(this);

    [RelayCommand]
    private void DismissForumListError()
    {
        if (IsForumListLoadFailed) ErrorText = string.Empty;
    }

    [RelayCommand]
    private Task LoadMoreForumPostsAsync() =>
        RunForumActionAsync(() => _forumList.LoadMoreAsync(this));

    private Task<ForumPostPage> ReadForumPageAsync(Guid forumId, string? cursor, CancellationToken token) =>
        _forumApi.GetForumPostsAsync(ServerAddress, _featureAccessToken, forumId,
            (ForumSortOrder)ForumSortIndex, ForumShowArchived, _appliedForumSearch, cursor, ForumTagFilter,
            ForumDirection, token);

    private void ApplyForumPosts(IEnumerable<ForumPostDto> posts, bool replace)
    {
        var seen = new HashSet<Guid>();
        var index = 0;
        foreach (var post in posts)
        {
            if (!seen.Add(post.Id)) continue;
            var unread = _coordinator.GetUnread(post.Id);
            if (!replace)
            {
                if (!_forumList.Contains(post.Id)) ForumPosts.Add(CreateRow());
                continue;
            }

            var previous = -1;
            for (var i = index; i < ForumPosts.Count; i++)
                if (ForumPosts[i].Post.Id == post.Id)
                {
                    previous = i;
                    break;
                }
            if (previous < 0) ForumPosts.Insert(index, CreateRow());
            else
            {
                if (previous != index) ForumPosts.Move(previous, index);
                if (!ForumPosts[index].Matches(post, unread)) ForumPosts[index] = CreateRow();
                else ForumPosts[index].RefreshActivity();
            }
            index++;

            ForumPostItem CreateRow() => new(post, unread, OpenForumPostAsync, ProfileSession);
        }
        if (replace)
            while (ForumPosts.Count > index) ForumPosts.RemoveAt(ForumPosts.Count - 1);
        RefreshForumParticipantAvatars();
    }

    private void TrackDisplayedForumPosts(NotifyCollectionChangedEventArgs args) =>
        _forumList.TrackPosts(ForumPosts, args);

    private void ResetForumPagination() => _forumList.Reset(this);

    private void ApplyForumListDefaults(ForumSettingsDto settings)
    {
        _applyingForumDefaults = true;
        try
        {
            var sort = _forumSortPreferences.GetValueOrDefault(settings.ForumId,
                ((int)settings.DefaultSortOrder, ForumSortDirection.Descending));
            ForumSortIndex = sort.Item1;
            ForumDirection = sort.Item2;
        }
        finally
        {
            _applyingForumDefaults = false;
        }
    }

    private void RememberForumSort()
    {
        if (!_applyingForumDefaults && _forumSelection is { } forum)
            _forumSortPreferences[forum] = (ForumSortIndex, ForumDirection);
    }

    private void ApplyForumListSettings(ForumSettingsDto settings)
    {
        ApplyForumAvailableTags(settings, !IsForumSettingsOpen);
        if (IsForumSettingsOpen) return;

        _forumSettings = settings;
        ForumGuidelines = settings.Guidelines;
        ForumGuidelinesDraft = settings.Guidelines;
        ForumDefaultSortIndex = (int)settings.DefaultSortOrder;
        ForumDefaultReaction = settings.DefaultReactionEmoji ?? string.Empty;
        ForumDefaultArchiveMinutes = settings.DefaultAutoArchiveMinutes;
    }

    [RelayCommand]
    private void ToggleForumComposer()
    {
        if (IsForumComposerOpen) IsForumComposerOpen = false;
        else if (CanCreateForumPost)
        {
            if (IsForumSettingsOpen && RequestForumEditDiscard(() =>
                {
                    DiscardForumEdit();
                    IsForumComposerOpen = true;
                })) return;
            IsForumSettingsOpen = false;
            IsForumListDraftDeleteRequested = false;
            IsForumComposerOpen = true;
        }
    }

    [RelayCommand]
    private void ToggleForumSettings()
    {
        if (IsForumSettingsOpen)
        {
            if (DeferForumEditorExit(() =>
                {
                    if (IsForumSettingsOpen) ToggleForumSettings();
                })) return;
            if (RequestForumEditDiscard(DiscardForumEdit)) return;
            IsForumSettingsOpen = false;
            return;
        }

        if (!CanEditForumSettings || _forumSettings is not { } settings ||
            settings.ForumId != SelectedSummary?.Id) return;
        ForumGuidelinesDraft = settings.Guidelines;
        ForumDefaultSortIndex = (int)settings.DefaultSortOrder;
        ForumDefaultReaction = settings.DefaultReactionEmoji ?? string.Empty;
        ForumDefaultArchiveMinutes = settings.DefaultAutoArchiveMinutes;
        ApplyForumAvailableTags(settings, true);

        IsForumSettingsOpen = true;
        _forumSettingsEdit = CaptureForumSettingsEdit();
    }

    [RelayCommand]
    private void ToggleForumPostEditor()
    {
        if (IsForumPostEditorOpen)
        {
            if (DeferForumEditorExit(() =>
                {
                    if (IsForumPostEditorOpen) ToggleForumPostEditor();
                })) return;
            if (RequestForumEditDiscard(DiscardForumEdit)) return;
            IsForumPostEditorOpen = false;
            return;
        }

        if (!CanEditForumPost || _selectedForumPost is not { } post) return;
        RestoreForumPostEditor(post);
        IsForumPostEditorOpen = true;
        _forumTopicEdit = CaptureForumTopicEdit();
    }

    private void RestoreForumPostEditor(ForumPostDto post)
    {
        _forumPostEditVersion = post.Version;
        ForumPostTitle = post.Title;
        RestoreForumPostTags(post);
        ForumThumbnails.Clear();
        // An absent preview can also mean that the current cover is hidden from this editor.
        if (post.ThumbnailAttachmentId is null)
            ForumThumbnails.Add(new ForumThumbnailChoice(null, TextValue.Resource("ForumKeepThumbnail"), Preserve: true));
        ForumThumbnails.Add(new ForumThumbnailChoice(null, TextValue.Resource("ForumAutomaticThumbnail")));
        var attachments = _coordinator.GetMessages(post.Id)
            .Where(message => message.AuthorId == post.AuthorId && !message.IsDeleted)
            .SelectMany(message => message.Attachments ?? []);
        foreach (var file in attachments)
            if (file is { IsUnavailable: false, AttachmentId: not null } &&
                FileContentKinds.CanUseAsThumbnail(file.FileName, file.ContentType))
                ForumThumbnails.Add(new ForumThumbnailChoice(file.AttachmentId, file.FileName));

        // The selected cover may be in an older reply outside the loaded page.
        if (post.Thumbnail is { IsUnavailable: false, AttachmentId: { } id } cover &&
            id == post.ThumbnailAttachmentId && ForumThumbnails.All(choice => choice.Id != id))
            ForumThumbnails.Add(new ForumThumbnailChoice(id, cover.FileName));
        ForumThumbnail = post.HasCustomThumbnail
            ? ForumThumbnails.FirstOrDefault(x => x.Id == post.ThumbnailAttachmentId) ?? ForumThumbnails[0]
            : ForumThumbnails[0];
    }

    [RelayCommand]
    private async Task ReloadForumPostEditorAsync()
    {
        var selected = SelectedSummary?.Id;
        var editor = _forumNavigation.EditorVersion;
        var matches = CaptureEditorGuard();
        if (HasUnsavedForumEdit && !await UnsavedChanges.ConfirmAsync(TextValue.Resource("UnsavedForumEdit"), this)) return;
        if (SelectedSummary?.Id != selected || editor != _forumNavigation.EditorVersion || !matches()) return;
        await ReloadForumPostEditorCoreAsync();
    }

    private Task ReloadForumPostEditorCoreAsync()
    {
        return RunForumActionAsync(async () =>
        {
            if (_selectedForumPost is not { } selected || !IsForumPostEditorOpen) return;
            var editor = _forumNavigation.EditorVersion;
            var local = CaptureForumTopicEdit();
            var revision = _coordinator.BootstrapRevision;
            var current =
                await _forumApi.GetForumPostAsync(ServerAddress, _featureAccessToken, selected.Id, _lifetimeToken);
            if (SelectedSummary?.Id != selected.Id || editor != _forumNavigation.EditorVersion ||
                !IsForumPostEditorOpen || !MatchesForumTopicEdit(local) || !TryUpdateOpenedForumPost(current, revision)) return;
            RestoreForumPostEditor(current);
            _forumTopicEdit = CaptureForumTopicEdit();
        });
    }

    [RelayCommand]
    private async Task ReloadForumSettingsAsync()
    {
        var selected = SelectedSummary?.Id;
        var editor = _forumNavigation.EditorVersion;
        var matches = CaptureEditorGuard();
        if (HasUnsavedForumEdit && !await UnsavedChanges.ConfirmAsync(TextValue.Resource("UnsavedForumEdit"), this)) return;
        if (SelectedSummary?.Id != selected || editor != _forumNavigation.EditorVersion || !matches()) return;
        await ReloadForumSettingsCoreAsync();
    }

    private Task ReloadForumSettingsCoreAsync()
    {
        return RunForumActionAsync(async () =>
        {
            if (!IsForumSettingsOpen || SelectedSummary is not { } forum || !CanEditForumSettings)
                return;
            var generation = _forumNavigation.EditorVersion;
            var local = CaptureForumSettingsEdit();
            var current = await _forumApi.GetForumAsync(ServerAddress, _featureAccessToken, forum.Id, _lifetimeToken);
            if (SelectedSummary?.Id != forum.Id || !IsForumSettingsOpen || !CanEditForumSettings ||
                generation != _forumNavigation.EditorVersion || local != CaptureForumSettingsEdit()) return;
            _forumNavigation.InvalidateEditor();
            _forumSettings = current;
            ForumGuidelines = current.Guidelines;
            ForumGuidelinesDraft = current.Guidelines;
            ForumDefaultSortIndex = (int)current.DefaultSortOrder;
            ForumDefaultReaction = current.DefaultReactionEmoji ?? string.Empty;
            ForumDefaultArchiveMinutes = current.DefaultAutoArchiveMinutes;
            ApplyForumAvailableTags(current, true);
            _forumSettingsEdit = CaptureForumSettingsEdit();
        });
    }

    public Task OpenForumPostAsync(ForumPostDto post) =>
        RunForumActionAsync(async () =>
        {
            var origin = SelectedSummary?.Id;
            var approval = await PrepareToLeaveEditorsAsync(post.Id, () => SelectedSummary?.Id == origin);
            if (approval is null) return;
            await _forumNavigation.OpenAsync(post.Id, _coordinator, (opened, settings) =>
            {
                CommitEditorLeave(approval);
                ApplyOpenedForumPost(opened, settings);
            }, () => IsValid(approval));
        });

    private async Task<bool> OpenResolvedForumPostAsync(ForumPostDto post, ForumSettingsDto settings, Func<bool> isCurrent,
        CancellationToken cancellationToken, ConfirmNavigation? confirmNavigation)
    {
        var opened = false;
        await _forumNavigation.RunNavigationAsync(isCurrent, async () =>
        {
            var approval = await PrepareToLeaveEditorsAsync(post.Id, isCurrent, confirmNavigation);
            if (approval is null) return;
            bool CanCommit() => isCurrent() && IsValid(approval);
            await _forumNavigation.CommitAsync(post, _coordinator, () =>
            {
                CommitEditorLeave(approval);
                ApplyOpenedForumPost(post, settings);
                opened = true;
            }, CanCommit, cancellationToken);
        }, error =>
        {
            if (isCurrent()) SetActionError(error);
        });
        return opened;
    }

    private void ApplyOpenedForumPost(ForumPostDto post, ForumSettingsDto settings)
    {
        _selectedForumPost = post;
        SetForumTagScope(post.ForumId);
        ApplyForumAvailableTags(settings, false);
        ForumSuggestedReaction = settings.DefaultReactionEmoji ?? string.Empty;
        SelectedChannelItem = new ChatChannelItem(post.Scope, 0, _coordinator.GetUnread(post.Id));
        NotifyForumCapabilities();
    }

    private async Task ReloadOpenedForumSettingsAsync(Guid forumId)
    {
        try
        {
            var settings = await _forumNavigation.ReloadSettingsAsync(forumId);
            if (settings is null || !CanApply()) return;
            ApplyForumAvailableTags(settings, false);
            ForumSuggestedReaction = settings.DefaultReactionEmoji ?? string.Empty;
            NotifyForumCapabilities();
        }
        catch (Exception error)
        {
            if (CanApply()) SetActionError(error);
        }
        return;

        bool CanApply() => _selectedForumPost?.ForumId == forumId && _coordinator.IsChannelReadable(forumId);
    }

    private bool TryUpdateOpenedForumPost(ForumPostDto post, long bootstrapRevision)
    {
        if (SelectedSummary?.Id != post.Id || _selectedForumPost?.Id != post.Id ||
            _selectedForumPost.Version > post.Version ||
            !_coordinator.TryUpdateOpenedForumPost(post, bootstrapRevision)) return false;

        _selectedForumPost = post;
        SelectedChannelItem = new ChatChannelItem(post.Scope, 0, _coordinator.GetUnread(post.Id));
        return true;
    }

    internal async Task ReloadOpenedForumPostAsync(Guid postId)
    {
        try
        {
            var revision = _coordinator.BootstrapRevision;
            var post = await _forumNavigation.ReloadPostAsync(postId);
            if (post is null || TryUpdateOpenedForumPost(post, revision)) return;

            // A new bootstrap may have overtaken the only notification of a topic change.
            if (revision == _coordinator.BootstrapRevision || SelectedSummary?.Id != postId ||
                !_coordinator.IsChannelReadable(postId)) return;
            revision = _coordinator.BootstrapRevision;
            post = await _forumNavigation.ReloadPostAsync(postId);
            if (post is not null) TryUpdateOpenedForumPost(post, revision);
        }
        catch (Exception error)
        {
            if (error is AppApiException { StatusCode: 403 or 404 }) await ReturnToForumAsync(error);
            else SetActionError(error);
        }
    }

    [RelayCommand]
    private async Task BackToForumAsync()
    {
        var origin = SelectedSummary?.Id;
        if (SelectedSummary?.CategoryId is not { } parent) return;
        var approval = await PrepareToLeaveEditorsAsync(parent, () => SelectedSummary?.Id == origin);
        if (approval is null) return;
        CommitEditorLeave(approval);
        await ReturnToForumAsync(null);
    }

    private async Task ReturnToForumAsync(Exception? reason)
    {
        var parent = SelectedSummary?.CategoryId;
        if (!IsForumTopic || parent is null) return;
        _selectedForumPost = null;
        ChannelSelection = Channels.FirstOrDefault(x => x.Summary.Id == parent);
        IsForumPostEditorOpen = false;
        var navigation = _forumNavigation.Version;
        try
        {
            await _coordinator.CloseForumPostAsync(_lifetimeToken);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (navigation == _forumNavigation.Version) ShowActionError(error, channelId: parent);
        }

        if (reason is not null && !_lifetimeToken.IsCancellationRequested &&
            navigation == _forumNavigation.Version && SelectedSummary?.Id == parent)
            SetActionError(reason);
    }

    [RelayCommand]
    private Task CreateForumPostAsync()
    {
        if (IsForumDraftDiscardRequested) return Task.CompletedTask;
        if (HasForumCreateAccess && SelectedSummary is { } current &&
            ForumTopicSubmissions.IsValid(ForumDraftTitle.Trim(), ForumDraftContent, ForumDraftFiles) &&
            ContainsMassMention(ForumDraftContent))
        {
            if (_approvedForumMassMention is not { } approved || !MatchesForumMassMention(approved))
            {
                _forumMassMention = new(current.Id, _forumNavigation.Version, ForumDraftTitle, ForumDraftContent,
                    [.. ForumDraftFiles]);
                OnPropertyChanged(nameof(IsForumMassMentionVisible));
                return Task.CompletedTask;
            }
            _approvedForumMassMention = null;
        }
        return RunForumActionAsync(async () =>
        {
            if (!HasForumCreateAccess || SelectedSummary is not { } forum) return;
            var navigation = _forumNavigation.Version;
            var title = ForumDraftTitle.Trim();
            if (!TryReadForumTopicTags(ForumDraftTags, ForumCustomTagDraft, out var tags, out var tagError))
            {
                ForumTagError = tagError;
                return;
            }

            if (!ForumTopicSubmissions.IsValid(title, ForumDraftContent, ForumDraftFiles))
            {
                ErrorText = TextValue.Resource("ForumDraftInvalid");
                return;
            }

            var draft = _forumDrafts.Read(forum.Id);
            var submission = _forumSubmissions.GetOrCreate(forum.Id, title, ForumDraftContent,
                (FileAttachmentDraft[])[.. ForumDraftFiles], tags, _fileTransfers,
                (request, ct) => _forumApi.CreateForumPostAsync(ServerAddress, _featureAccessToken, forum.Id, request, ct));

            var post = await submission.SubmitAsync(_lifetimeToken);
            if (!_forumSubmissions.IsCurrent(forum.Id, submission)) return;
            _forumSubmissions.Remove(forum.Id);
            if (!ReferenceEquals(_forumDrafts.Read(forum.Id), draft)) return;
            _forumDrafts.Remove(forum.Id);
            if (SelectedSummary?.Id == forum.Id)
            {
                ForumDraftTitle = string.Empty;
                ForumDraftContent = string.Empty;
                RestoreForumTagDraft([], null);
                ForumDraftFiles.Clear();
                IsForumComposerOpen = false;
            }

            if (SelectedSummary?.Id != forum.Id || navigation != _forumNavigation.Version) return;
            post = await _forumApi.GetForumPostAsync(ServerAddress, _featureAccessToken, post.Id, _lifetimeToken);
            if (SelectedSummary?.Id != forum.Id || navigation != _forumNavigation.Version) return;
            await _forumNavigation.CommitAsync(post, _coordinator, () =>
            {
                _selectedForumPost = post;
                ForumSuggestedReaction = _forumSettings?.DefaultReactionEmoji ?? string.Empty;
                SelectedChannelItem = new ChatChannelItem(post.Scope, 0, 0);
            });
        });
    }

    internal void ShowForumAttachmentError()
    {
        ErrorText = TextValue.Resource("UiCouldNotOpenTheFileCheckThatItExists");
    }

    public Task SelectForumFilesAsync(IEnumerable<string> paths)
    {
        if (!CanAttachForumFiles || SelectedSummary is not { } forum) return Task.CompletedTask;
        var navigation = _forumNavigation.Version;
        var generation = _forumAttachmentComposerGeneration;
        return SelectForumFilesCoreAsync(paths, () => generation == _forumAttachmentComposerGeneration &&
            IsCurrentForumAttachmentSelection(forum.Id, navigation));
    }

    private async Task SelectForumFilesCoreAsync(IEnumerable<string> paths, Func<bool> isCurrent)
    {
        var selection = paths.ToArray();
        if (!isCurrent()) return;

        try
        {
            var limits = await _fileTransfers.RefreshPolicyAsync(_lifetimeToken);
            if (!isCurrent()) return;
            _fileLimits = limits;
            ErrorText = string.Empty;
            foreach (var path in selection)
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists || info.Length < 1) throw new IOException();
                    var file = new FileAttachmentDraft(Guid.NewGuid(), info.Name, info.Length, info.FullName,
                        info.LastWriteTimeUtc);
                    if (TextCompositionPolicy.CanAddAttachment(ForumDraftFiles, file, limits))
                        ForumDraftFiles.Add(file);
                    else ErrorText = TextValue.Resource("ForumFileRejected", info.Name);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    ErrorText = TextValue.Resource("ForumFileRejected", Path.GetFileName(path));
                }
        }
        catch (Exception error)
        {
            if (isCurrent())
                ErrorText = FileTransferErrorText.Describe(error) ??
                            TextValue.Resource("UiCouldNotReadTheServerFilePolicyRetry");
        }
    }

    [RelayCommand]
    private void RemoveForumFile(FileAttachmentDraft? file)
    {
        if (file is not null) ForumDraftFiles.Remove(file);
    }

    private Task RunForumActionAsync(Func<Task> action) =>
        _forumNavigation.RunActionAsync(action, error => SetActionError(error));
}
