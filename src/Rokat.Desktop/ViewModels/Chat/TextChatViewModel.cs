using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Audio;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;
using Rokat.Contracts;
using Rokat.Desktop.Infrastructure;
using Rokat.Desktop.Infrastructure.Collections;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Profiles;
using Serilog;
using Serilog.Events;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Coordinates one server's channel hierarchy, message actions and transient text presence for the desktop shell.</summary>
public sealed partial class TextChatViewModel : ObservableObject, IAsyncDisposable
{
    public UnsavedChangesPrompt UnsavedChanges { get; internal set; } = new();

    private readonly TextChannelCoordinator _coordinator;
    private readonly TextChannelNavigationPreferences _navigationPreferences;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly CancellationToken _lifetimeToken;
    private Task? _transientLoop;
    private readonly ServerApiDependencies _apis;
    private readonly IAppApi _directoryApi;

    [ObservableProperty] private partial ProfileSession? ProfileSession { get; set; }
    [ObservableProperty] public partial bool IsAvailable { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedChannelItem))]
    private partial Models.Chat.ChatChannelItem? ChannelSelection { get; set; }

    public MessageComposerViewModel Composer { get; }

    public string Draft
    {
        get => Composer.Draft;
        set => Composer.Draft = value;
    }

    private bool _suppressSelectionActions;
    private bool _viewActive;
    private readonly TextVisibleReadCursor _readCursor;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUseMarkdown), nameof(CanAttachFiles), nameof(CanDownloadAttachments),
        nameof(ComposeStatusText))]
    private partial ChannelPermission Permissions { get; set; }

    private Guid? _messageChannelId;

    private FileTransferLimits? _fileLimits;
    private bool _attachmentSubmissionPending;
    private readonly FileTransferCoordinator _fileTransfers;
    private readonly SemaphoreSlim _credentialGate = new(1, 1);
    internal IMessenger NavigationMessenger { get; }
    internal Guid NavigationToken { get; } = Guid.NewGuid();
    internal ChatMessageSource MessageSource => new(ContextKey, NavigationToken);
    private string _appliedAccessToken;
    private IReadOnlyList<ChannelSummary>? _channelSnapshot;
    private int _channelRefreshScheduled;
    private IReadOnlyList<MessageDto>? _messageSnapshot;
    private ChannelPermission _messagePermissions;
    private bool _messageArchived;
    private ProfileSession? _messageProfileSession;
    private IReadOnlyList<MessageDto>? _messageAvatarSnapshot;
    private ProfileSession? _messageAvatarProfileSession;

    public TextChatViewModel(ServerContext context, ServerApiDependencies apis,
        Func<ITextRealtimeClient> realtimeFactory, ILogger logger, INotificationService? notificationService = null,
        TextNotificationPreferences? notificationPreferences = null, IEventSoundPlayer? notificationSound = null,
        TextChannelNavigationPreferences? navigationPreferences = null,
        TextHistoryCacheOptions? historyCacheOptions = null, IMessenger? navigationMessenger = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(apis);
        ArgumentNullException.ThrowIfNull(realtimeFactory);
        SessionContext = context;
        NavigationMessenger = navigationMessenger ?? new WeakReferenceMessenger();
        _lifetimeToken = _lifetime.Token;
        ReadAttachmentImage = ReadAttachmentImageAsync;
        ReadAttachmentVideo = OpenAttachmentVideoAsync;
        ReadAttachmentContent = ReadAttachmentContentAsync;
        ReadForumThumbnail = ReadForumThumbnailAsync;
        Downloads = new Files.FileDownloadsViewModel(_lifetimeToken);
        Downloads.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(Files.FileDownloadsViewModel.RowCount))
                OnPropertyChanged(nameof(HasFileActivity));
        };
        AttachmentSends.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasFileActivity));
        _logger = logger;
        ChannelSettings = new Administration.ChannelSettingsViewModel();
        _apis = apis;
        var reads = new ChatReadContext(context, () => _featureAccessToken,
            () => _historySelectionLifetime.Token, _lifetimeToken);
        _forumNavigation = new ForumNavigationSession(apis.Forums, reads, () => SelectedSummary?.Id);
        _botFiles = new BotResultFiles(apis.Bots, reads, RequireBotMessageFile);
        _playbackReader = new AttachmentPlaybackReader(apis.Playback, apis.FileContent, reads,
            () => SelectedSummary?.Id, CanReadPlayback);
        _linkPreviewReader = new LinkPreviewReader(apis.LinkPreviews, reads, RequireLinkPreviewAccess);
        _directoryApi = apis.Application;
        _voicePresenceApi = apis.Media;
        _navigationPreferences = navigationPreferences ?? new TextChannelNavigationPreferences();
        InitializeFeatures(context, apis.Management, notificationService, notificationPreferences,
            notificationSound);
        var token = context.SessionToken ?? throw new InvalidOperationException("A connected session is required.");
        _appliedAccessToken = token;
        _fileTransfers = new FileTransferCoordinator(apis.Files, context.ServerAddress,
            FileUploadScope.MessageAttachment, token);
        _botRealtime = realtimeFactory();
        _botRealtime.BotInteractionChanged += OnBotInteractionChangedAsync;
        _coordinator = new TextChannelCoordinator(
            new TextContextKey(context.InstanceId, context.UserId), context.UserId,
            context.ServerAddress, token, apis.Text, _botRealtime,
            readStatePath: DesktopProfileFiles.ReadStatePath(context.ServerAddress, context.InstanceId, context.UserId),
            historyCacheOptions: historyCacheOptions, profileFileAccess: DesktopProfileFiles.Adapter);
        Composer = new MessageComposerViewModel(new TextContextKey(context.InstanceId, context.UserId),
            () => _fileLimits);
        Composer.DraftChanged += OnComposerDraftChanged;
        Composer.ReplyTargetChanged += OnComposerReplyTargetChanged;
        Composer.AttachmentsChanged += OnComposerAttachmentsChanged;
        _directoryRefresh = CreateMemberDirectoryRefresh();
        _supersededMessageAuthorNameLimit = (historyCacheOptions ?? new TextHistoryCacheOptions()).TotalMessages;
        MemberDirectory.PropertyChanged += (_, _) =>
        {
            InvalidateMentionIndex();
            RefreshMessageAuthorNames();
            RefreshRecognizedMentions();
            OnPropertyChanged(nameof(MemberDirectory));
        };
        _voicePresenceRefresh = CreateVoicePresenceRefresh();
        _readCursor = new TextVisibleReadCursor(MarkVisibleReadAsync, _coordinator.GetReadSequence,
            _coordinator.IsChannelReadable,
            exception => _logger.WriteSafeFailure(exception, "MarkReadCursor", LogEventLevel.Debug));
        Messages.CollectionChanged += OnHistoryRowsChanged;
        _coordinator.StateChanged += OnCoordinatorStateChanged;
        _coordinator.SessionRevoked += OnProfileSessionRevoked;
        _coordinator.SnapshotChanged += OnCoordinatorSnapshotChanged;
        _coordinator.ServerInfoChanged += info => Dispatcher.UIThread.Post(() => ServerInfoChanged?.Invoke(this, info));
        _coordinator.VoicePresenceChanged += OnVoicePresenceChanged;
        _coordinator.QuickNotificationReceived += OnQuickNotificationReceived;
        _coordinator.MemberModerationNoticeReceived += OnMemberModerationNoticeReceived;
        _coordinator.ProfileChanged += OnCoordinatorProfileChanged;
        _coordinator.GameActivityChanged += OnGameActivityChanged;
        _coordinator.GameActivityPublishFailed += OnGameActivityPublishFailed;
        _coordinator.MemberPresenceChanged += OnMemberPresenceChanged;
        _coordinator.ChannelParticipantChanged += OnChannelParticipantChanged;
        _coordinator.ChannelChanged += OnCoordinatorChannelChanged;
        _coordinator.OutgoingChanged += OnOutgoingChanged;
        _coordinator.DeliveryNotificationRequested += OnDeliveryNotificationRequested;
        _coordinator.OperationFailed += OnOperationFailed;
        _coordinator.PresenceFailed += OnPresenceFailed;
        _coordinator.PresenceRecovered += OnPresenceRecovered;
        _coordinator.ScopeRevoked += OnScopeRevoked;
        _coordinator.ReadPositionReset += _readCursor.ResetHistory;
        _coordinator.NotificationBannersDisabled += OnNotificationBannersDisabled;
        _coordinator.ProfileChannelMuteChanged += OnProfileChannelMuteChanged;
        _coordinator.DeviceNotificationRoutingChanged += OnDeviceNotificationRoutingChanged;

        _contentLinks = new ChatContentLinks(apis.Text, apis.Forums, reads, _coordinator);
        _polls = new MessagePollSession(apis.Text, reads, _featureLoads, IsCurrentFeatureMessage,
            _coordinator.MergeMessageSnapshot);
        _pinRefresh = new PinnedMessageSession(apis.Text, reads, id => SelectedChat is { CanRead: true } channel &&
            channel.Id == id && _coordinator.IsChannelReadable(id));
        InitializeChatFeatures();
        InitializeVoiceMessages();

        InitializeForums();
        InitializeAutoModeration();
        LoadNotificationSettings();
        _cacheRegistration = ClientCache.Shared.Register(() =>
        {
            ClearDataCache();
            return Task.CompletedTask;
        }, ResumeDataLoading);
    }

    public ObservableCollection<Models.Chat.ChatChannelItem> Channels { get; } = [];

    public IEnumerable<Models.Chat.ChatChannelItem> TextNavigationChannels =>
        Channels.Where(item => item.Summary.Type != ChannelType.Voice);

    public BatchObservableCollection<Models.Chat.ChatMessageItem> Messages { get; } = [];
    public ObservableCollection<FileAttachmentDraft> DraftAttachments => Composer.DraftAttachments;

    public Models.Chat.ChatMessageItem? ReplyTarget
    {
        get => Composer.ReplyTarget;
        private set => Composer.SetReplyTarget(value);
    }

    public bool HasReplyTarget => Composer.HasReplyTarget;

    public event Action<TextChatViewModel>? KickedFromServer;
    public event Action<TextChatViewModel, ProfileChanged>? ProfileChanged;
    public event Action<TextChatViewModel, ServerInfoResponse>? ServerInfoChanged;

    private void OnDeviceNotificationRoutingChanged(TextChannelCoordinator coordinator)
    {
        if (!ReferenceEquals(coordinator, _coordinator)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetimeToken.IsCancellationRequested || !ReferenceEquals(coordinator, _coordinator)) return;
            OnPropertyChanged(nameof(DeviceNotificationMode));
            OnPropertyChanged(nameof(IsNotificationDevice));
        });
    }
    public event Action<TextChatViewModel, QuickNotificationReceived>? QuickNotificationReceived;
    public event Action<TextChatViewModel, MemberModerationNotice>? MemberModerationNoticeReceived;

    internal void SetProfileSession(ProfileSession? session)
    {
        ProfileSession = session;
        if (_coordinator.Snapshot?.Profile is { } profile) session?.ApplyProfile(profile);
        foreach (var channel in VoiceChannels) channel.SetProfileSession(session);
        foreach (var message in Messages) message.SetProfileSession(session);
        foreach (var message in HistoryRetention.Retained.Values) message.SetProfileSession(session);
        RefreshMessageAvatarScope();
        RefreshForumParticipantAvatars();
    }

    public TextContextKey ContextKey => _coordinator.Context;
    public Guid UserId => _coordinator.UserId;
    public string ServerName => SessionContext.ServerName;
    internal CancellationToken LifetimeToken => _lifetimeToken;
    public Uri ServerAddress => SessionContext.ServerAddress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenAdministration))]
    public partial ChannelPermission AdministrationPermissions { get; private set; }

    public bool CanOpenAdministration => AdministrationPermissions.HasFlag(ChannelPermission.OpenAdminPanel);

    public bool CanCreateTemporaryRooms =>
        _coordinator.ServerPermissions.HasFlag(ChannelPermission.CreateTemporaryRooms);

    private ChannelSummary? SelectedChat => SelectedSummary is { } channel &&
                                            (channel.Type is ChannelType.Text or ChannelType.ForumPost ||
                                             channel.IsTemporary)
        ? channel
        : null;

    public ServerAppearanceDto? ServerAppearance => _coordinator.ServerAppearance;
    public Files.FileDownloadsViewModel Downloads { get; }
    public bool HasFileActivity => AttachmentSends.Count > 0 || Downloads.RowCount > 0;

    [ObservableProperty] public partial TextValue AttachmentErrorText { get; private set; } = string.Empty;

    internal sealed record ChatAttachmentSource(Guid ChannelId, Guid MessageId, FileAttachmentDto Attachment);

    /// <summary>Captures the message and channel before a download leaves the current view.</summary>
    internal ChatAttachmentSource? CaptureAttachmentSource(FileAttachmentDto attachment)
    {
        if (!CanDownloadAttachments || SelectedSummary is not { } channel ||
            attachment.AttachmentId is null || attachment.IsUnavailable) return null;
        var message = Messages.FirstOrDefault(row => !row.IsDeleted && row.Message.ChannelId == channel.Id &&
            row.Attachments.Any(item => item.AttachmentId == attachment.AttachmentId &&
                item.FileId == attachment.FileId && !item.IsUnavailable));
        return message is null ? null : new ChatAttachmentSource(channel.Id, message.Message.MessageId, attachment);
    }

    /// <summary>Reads an attachment from the currently selected conversation.</summary>
    public async Task ReadAttachmentAsync(FileAttachmentDto attachment, Stream destination, bool preview = false,
        IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        var source = await Dispatcher.UIThread.InvokeAsync(() => CaptureAttachmentSource(attachment),
            DispatcherPriority.Default, cancellationToken);
        if (source is null)
            throw new InvalidOperationException("The attachment is no longer available in this conversation.");
        await WithAttachmentAccessAsync(source, token =>
            ReadAttachmentAsync(source, destination, preview, progress, token), cancellationToken);
    }

    internal Task WithAttachmentAccessAsync(ChatAttachmentSource source, Func<CancellationToken, Task> operation,
        CancellationToken cancellationToken) =>
        WithAttachmentAccessAsync(source, async token =>
        {
            await operation(token).ConfigureAwait(false);
            return true;
        }, cancellationToken);

    internal async Task<T> WithAttachmentAccessAsync<T>(ChatAttachmentSource source, Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken);
        // Revocation is raised while the coordinator invalidates the scope. Observe it directly
        // so a download in another channel does not wait for the UI notification.
        void OnRevoked(TextChannelCoordinator _, Guid channel)
        {
            if (channel != source.ChannelId) return;
            try { linked.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        _coordinator.ScopeRevoked += OnRevoked;
        try
        {
            if (!_coordinator.IsChannelReadable(source.ChannelId) ||
                !_coordinator.GetChannelPermissions(source.ChannelId).HasFlag(ChannelPermission.ViewChannel))
                throw new OperationCanceledException(linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            return await operation(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            _coordinator.ScopeRevoked -= OnRevoked;
        }
    }

    internal async Task ReadAttachmentAsync(ChatAttachmentSource source, Stream destination, bool preview = false,
        IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        var api = _apis.Files;
        var id = source.Attachment.AttachmentId;
        if (!id.HasValue || !await IsAttachmentAvailableAsync(source, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("The attachment is no longer available in this conversation.");
        var accessToken = _featureAccessToken;
        await using var counted = new FileReadCounterStream(destination);
        await api.ReadFileAsync(ServerAddress, accessToken, id.Value, true, preview, counted,
            preview ? FilePreviewLimits.MaximumBytes : Math.Max(1, source.Attachment.Size), progress,
            cancellationToken).ConfigureAwait(false);
        if (!preview && counted.WrittenBytes != source.Attachment.Size)
            throw new InvalidDataException("The original download is incomplete.");
        cancellationToken.ThrowIfCancellationRequested();
        if (!await IsAttachmentAvailableAsync(source, cancellationToken).ConfigureAwait(false))
            throw new OperationCanceledException(cancellationToken);
    }

    private async Task<bool> IsAttachmentAvailableAsync(ChatAttachmentSource source, CancellationToken token)
    {
        if (source.Attachment.IsUnavailable || !_coordinator.IsChannelReadable(source.ChannelId) ||
            !_coordinator.GetChannelPermissions(source.ChannelId).HasFlag(ChannelPermission.ViewChannel)) return false;
        var message = await _coordinator.GetStoredMessageSnapshotAsync(source.ChannelId, source.MessageId, token)
            .ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        // A cleared session cache has no local evidence. The server still authorizes the request.
        return message is null || !message.IsDeleted && message.Attachments?.Any(item =>
            item.AttachmentId == source.Attachment.AttachmentId && item.FileId == source.Attachment.FileId &&
            !item.IsUnavailable) == true;
    }

    public Models.Chat.ChatChannelItem? SelectedChannelItem
    {
        get => ChannelSelection;
        set
        {
            if (value is null && !_suppressSelectionActions && ChannelSelection is not null)
            {
                // Preserve the remembered channel while the server's ItemsSource changes.
                Dispatcher.UIThread.Post(() => OnPropertyChanged());
                return;
            }

            if (value is not null && !value.IsSelectable) return;
            if (!_suppressSelectionActions && !TryLeaveMessageOrForumEdit(value)) return;
            ChannelSelection = value;
        }
    }

    partial void OnChannelSelectionChanged(Models.Chat.ChatChannelItem? oldValue, Models.Chat.ChatChannelItem? newValue)
    {
        if (oldValue?.Summary.Id != newValue?.Summary.Id)
        {
            UnsavedChanges.CancelFor(this);
            _editNavigationVersion++;
            RememberChannelReply(oldValue?.Summary.Id);
        }
        // Preserve the selected row's indent while navigation containers are rebuilt.
        oldValue?.SetCurrent(false);
        newValue?.SetCurrent(true);
        if (_suppressSelectionActions) return;
        if (oldValue is { Summary.CanRead: true } && newValue is { Summary.CanRead: true } &&
            oldValue.Summary.Id == newValue.Summary.Id && oldValue.Summary.Type == newValue.Summary.Type)
        {
            RefreshSelectedChannelMetadata();
            return;
        }
        if (oldValue?.Summary.Id != newValue?.Summary.Id)
        {
            _explicitChannelSelection++;
            if (_selectionMessageNavigationId is null && !IsNavigatingToForumResult)
                SearchPanel?.CancelNavigationExcept(default);
        }
        OnSelectedChannelChanged();
    }

    public ChannelSummary? SelectedSummary => SelectedChannelItem?.Summary;

    partial void OnPermissionsChanged(ChannelPermission oldValue, ChannelPermission newValue)
    {
        if (oldValue != newValue) Composer.InvalidateAttachmentScope();
        if (oldValue.HasFlag(ChannelPermission.AttachFiles) && !newValue.HasFlag(ChannelPermission.AttachFiles))
            DiscardBotFileSelections();
    }
    private void OnComposerDraftChanged(string value)
    {
        if (IsMassMentionConfirmationVisible) CancelMassMention();
        RefreshRecognizedMentions();
        OnPropertyChanged(nameof(Draft));
        SendCommand.NotifyCanExecuteChanged();
        if (SelectedSummary is { } channel) _coordinator.SetDraft(channel.Id, value);
        UpdateBotDraft(value);
        if (!value.TrimStart().StartsWith('/')) ScheduleTyping(value);
    }

    private void OnComposerReplyTargetChanged(Models.Chat.ChatMessageItem? _)
    {
        _replySelectionVersion++;
        if (IsMassMentionConfirmationVisible) CancelMassMention();
        OnPropertyChanged(nameof(ReplyTarget));
        OnPropertyChanged(nameof(HasReplyTarget));
        SendCommand.NotifyCanExecuteChanged();
        OnReplyTargetChanged();
    }

    private void OnComposerAttachmentsChanged()
    {
        if (IsMassMentionConfirmationVisible) CancelMassMention();
        OnPropertyChanged(nameof(DraftAttachments));
        OnPropertyChanged(nameof(ComposeStatusText));
        SendCommand.NotifyCanExecuteChanged();
        RefreshBotCommandPresentation();
    }

    private void OnReplyTargetChanged()
    {
        RefreshHistoryProtection();
        BotIncludeTargetMessage = false;
        BotIncludeTargetUser = false;
        BotSelectedText = string.Empty;
        BotAllowSelectedTextPublication = false;
    }

    [ObservableProperty] public partial TextValue ConnectionStateText { get; private set; } = string.Empty;

    [ObservableProperty] public partial TextValue TypingText { get; private set; } = string.Empty;

    /// <summary>Tracks whether this channel is actually shown in the active desktop window.</summary>
    public void SetViewActive(bool value)
    {
        var changed = _viewActive != value;
        _viewActive = value;
        var visible = IsAvailable && value && SelectedChat is { CanRead: true } channel
            ? channel.Id
            : (Guid?)null;
        _coordinator.SetVisibleChannel(visible);
        _readCursor.SetVisibleChannel(visible);
        if (value) ReactivateBotPanels();
        if (!changed) return;
        RefreshBotAvailabilityDemand();
        if (value)
        {
            RefreshTyping();
            RefreshParticipantView();
            EnsureSelectedHistory();
        }
        else
        {
            _visiblePolls.Clear();
            _reportedPolls.Clear();
        }

        SignalTransientRefresh();
    }

    /// <summary>Advances reading only for message containers intersecting the visible viewport.</summary>
    public void ReportVisibleMessage(MessageDto message)
    {
        if (!IsAvailable || !_viewActive) return;
        _coordinator.ReportVisibleMessage(_readCursor, message);
    }

    public bool CanCompose => SelectedChat is { } channel && CanComposeInChannel(channel) &&
                              _coordinator.IsChannelReadable(channel.Id) && !_coordinator.IsTimedOut;

    // Forum summaries also use IsArchived to mark locked topics. CanSend includes the moderator exception.
    private bool CanComposeInChannel([NotNullWhen(true)] ChannelSummary? channel)
    {
        return channel is { CanRead: true, CanSend: true } &&
               (!channel.IsArchived || channel.Type == ChannelType.ForumPost) &&
               (channel.Type != ChannelType.ForumPost ||
                _selectedForumPost is { ArchivedAt: null } post && post.Id == channel.Id && !IsForumParentArchived);
    }

    public bool CanUseMarkdown => Permissions.HasFlag(ChannelPermission.UseMarkdown);

    public bool HasReadableChannels => Channels.Any(item => item.IsSelectable);

    public TextValue EmptyChannelText =>
        HasReadableChannels ? string.Empty : TextValue.Resource("NoReadableTextChannels");

    [ObservableProperty] public partial long TotalUnreadCount { get; private set; }
    [ObservableProperty] public partial long NotificationUnreadCount { get; private set; }
    public TextValue ChannelTitle => SelectedSummary?.Name ?? EmptyChannelText;

    public TextValue ComposeStatusText => _coordinator.IsTimedOut
        ? MemberTimeoutText
        : DraftAttachments.Count > 0 && !CanAttachFiles
            ? TextValue.Resource("ChatAttachmentsNotAllowed")
            : SelectedSummary switch
            {
                // The topic header already explains the archive and provides the restore action.
                { Type: ChannelType.ForumPost } when _selectedForumPost?.ArchivedAt is not null => string.Empty,
                { Type: ChannelType.ForumPost, IsArchived: true, CanSend: false } =>
                    TextValue.Resource("ForumReadOnlyReply"),
                { Type: ChannelType.Text, IsArchived: true } when Permissions.HasFlag(ChannelPermission.ManageMessages) =>
                    TextValue.Resource("ArchivedModeratorHint"),
                { IsArchived: true } channel when !CanComposeInChannel(channel) => TextValue.Resource("ArchivedReadOnly"),
                { Type: ChannelType.Category } => TextValue.Resource("CategoryHeader"),
                { CanSend: false } => TextValue.Resource("ChannelReadOnly"),
                _ => string.Empty
            };

    public bool CanReconnect => _coordinator.State is TextConnectionState.Reconnecting or TextConnectionState.Failed
        or TextConnectionState.Disconnected;

    // Updating an existing channel must not invalidate the draft, history or pending composer actions.
    private void RefreshSelectedChannelMetadata()
    {
        RefreshForumSelection();
        StartChannelFeatureLoad();
        RefreshMessages();
        RefreshFeatureMutationPermissions();
        SetViewActive(_viewActive);
        NotifySelectedChannel();
    }

    private void OnSelectedChannelChanged()
    {
        if (_suppressSelectionActions) return;
        // The timeline can request history synchronously from the selection notifications below.
        var previousHistorySelection = _historySelectionLifetime;
        _historySelectionLifetime = new CancellationTokenSource();
        previousHistorySelection.Cancel();
        previousHistorySelection.Dispose();
        ResetBotCommandScope();
        if (IsMassMentionConfirmationVisible) CancelMassMention();
        PendingMessageNavigationId = _selectionMessageNavigationId;
        RefreshForumSelection();
        RefreshSearchScope();
        if (_errorOwner is { } owner && owner.StartsWith("presence:", StringComparison.Ordinal) &&
            owner != $"presence:{SelectedSummary?.Id}") ClearActionError(owner);
        if (_errorOwner is { } messageOwner &&
            (messageOwner.StartsWith("edit:", StringComparison.Ordinal) ||
             messageOwner.StartsWith("restore:", StringComparison.Ordinal) ||
             messageOwner.StartsWith("delete:", StringComparison.Ordinal))) ClearActionError(messageOwner);
        CancelPendingTyping();
        if (SelectedChat is { CanRead: true } selected)
            _navigationPreferences.Remember(ContextKey, SessionContext.ServerAddress, selected.Id);
        Draft = SelectedSummary is { } channel ? _coordinator.GetDraft(channel.Id) ?? string.Empty : string.Empty;
        Composer.SetChannel(SelectedChat is { CanRead: true } chat ? chat.Id : null);
        RefreshExtendedChatActions();
        StartChannelFeatureLoad();
        EnsureSelectedHistory();
        RefreshMessages();
        RestoreChannelReply();
        RefreshTyping();
        SetViewActive(_viewActive);
        NotifySelectedChannel();
    }

    private void NotifySelectedChannel()
    {
        OnPropertyChanged(nameof(SelectedSummary));
        OnPropertyChanged(nameof(CanCompose));
        OnPropertyChanged(nameof(ChannelTitle));
        OnPropertyChanged(nameof(ComposerPlaceholder));
        OnPropertyChanged(nameof(ComposeStatusText));
        SendCommand.NotifyCanExecuteChanged();
    }

    private async Task MarkVisibleReadAsync(Guid channel, long sequence, CancellationToken cancellationToken)
    {
        await _coordinator.MarkReadAsync(channel, sequence, cancellationToken).ConfigureAwait(false);
        // Post badge updates so chat disposal on the UI thread can finish the cursor worker.
        Dispatcher.UIThread.Post(() =>
        {
            if (!_lifetime.IsCancellationRequested) RefreshChannelBadges();
        });
    }

    private void RefreshTyping()
    {
        if (SelectedChat is not { } channel)
        {
            _typingExpiresAt = null;
            TypingText = string.Empty;
            return;
        }

        var indicators = _coordinator.GetTyping(channel.Id, _coordinator.ServerUtcNow);
        _typingExpiresAt = indicators.Count == 0 ? null : indicators.Min(item => item.ExpiresAt);
        var names = indicators.Select(item => item.DisplayName).Distinct().ToArray();
        TypingText = names.Length switch
        {
            0 => string.Empty,
            1 => TextValue.Format(TextValue.Resource("TypingOne"), names[0]),
            _ => TextValue.Format(TextValue.Resource("TypingMany"), string.Join(", ", names))
        };
        if (_viewActive) SignalTransientRefresh();
    }

    private void RefreshChannelBadges()
    {
        foreach (var item in Channels)
            item.UnreadCount = _coordinator.GetUnread(item.Summary.Id);
        TotalUnreadCount = Channels.Where(item => item.IsSelectable).Sum(item => item.UnreadCount);
        RefreshNotificationUnreadCount();
    }

    private void RefreshNotificationUnreadCount() => NotificationUnreadCount = Channels.Where(item => item.IsSelectable)
        .Sum(item => _coordinator.GetNotificationUnreadCount(item.Summary.Id));

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(IsBotCommandOpen):
                RefreshBotAvailabilityDemand();
                break;
            case nameof(BotCommandError):
                OnBotCommandErrorChanged();
                break;
            case nameof(IsBotCommandBusy):
                RefreshBotCommandPresentation();
                break;
            case nameof(BotCommandSearch):
                FilterBotCommands();
                break;
            case nameof(ForumDefaultArchiveMinutes):
                OnPropertyChanged(nameof(ForumDefaultArchiveChoice));
                break;
            case nameof(ForumSearchQuery):
                OnForumSearchQueryChanged();
                break;
            case nameof(ForumDraftTitle) or nameof(ForumDraftContent):
                SaveForumDraft();
                break;
            case nameof(ForumSortIndex):
                OnForumSortIndexChanged();
                break;
            case nameof(ForumShowArchived):
                OnForumShowArchivedChanged();
                break;
            case nameof(ForumDirection):
                OnForumDirectionChanged();
                break;
            case nameof(ForumTagFilter):
                OnForumTagFilterChanged();
                break;
            case nameof(ForumCustomTagDraft):
                OnForumCustomTagDraftChanged();
                break;
            case nameof(ForumPostCustomTagDraft):
                ForumPostTagError = string.Empty;
                break;
            case nameof(ManagementSelection):
                if (!_suppressManagementSelectionActions) RefreshManagementSelection();
                break;
            case nameof(IsPollComposerOpen):
                OnPropertyChanged(nameof(FeatureComposerContent));
                break;
            case nameof(VoiceMessageError):
                OnVoiceMessageErrorChanged();
                break;
        }

        base.OnPropertyChanged(e);
    }
}
