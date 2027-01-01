using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Application.DirectMessages;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Serilog;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Shows local direct conversations and owns their editor, search, verification and delivery states.</summary>
public sealed partial class DirectMessagesViewModel : ObservableObject, IDisposable
{
    private readonly DirectMessageService _service;
    private readonly CancellationToken _lifetime;
    private readonly ILogger? _logger;
    private readonly DirectMessageActionRunner _actions;
    private readonly DirectMessageDrafts _drafts = new();
    private string _editOriginalText = string.Empty;
    private long _editRevision;
    public UnsavedChangesPrompt UnsavedChanges { get; internal set; } = new();
    internal bool HasUnsavedEdit => EditingMessage is not null && EditText != _editOriginalText;
    private bool _visible;
    private bool _updating;
    private int _refreshQueued;
    private long _navigationVersion;
    private DirectConversationKey? _openingConversation;
    internal long ConversationVersion { get; private set; }
    internal long DraftRevision => Selected is { } selected ? _drafts.Revision(selected.Key) : 0;
    private long _applyingNavigationVersion;
    private DirectConversationKey? _historyKey;
    private DirectMessageHistorySnapshot _historySnapshot;
    private IReadOnlySet<Guid>? _openingUnread;

    internal DirectMessagesViewModel(DirectMessageService service, CancellationToken lifetime, ILogger? logger = null)
    {
        _service = service;
        _lifetime = lifetime;
        _logger = logger;
        _fileDraftStore = new DirectFileDraftStore(files => FileDrafts = files);
        _actions = new DirectMessageActionRunner(logger, () => Selected?.Key, error => Error = error,
            busy => IsBusy = busy, lifetime);
        service.Changed += ScheduleRefresh;
        service.TransferChanged += ScheduleTransferRefresh;
        service.ConversationDeleted += OnConversationDeleted;
        ScheduleRefresh();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoConversations), nameof(ShowConversationListWarning),
        nameof(HasStorageWarningInConversationPane), nameof(ShowEmptyConversation))]
    public partial IReadOnlyList<DirectConversationOverview> Conversations { get; private set; } = [];
    public IReadOnlyList<DirectMessageRow> Messages => _rows;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowComposeWarning), nameof(ShowFileDrafts))]
    [NotifyPropertyChangedFor(nameof(HasConversation), nameof(ServerLabel), nameof(VerificationEmoji), nameof(CanVerifySelected),
        nameof(CanCompose), nameof(CanSaveEdit), nameof(CanDeleteMessage), nameof(CanEditMessage), nameof(CanOfferDraft), nameof(MuteLabel),
        nameof(BlockLabel), nameof(ShowConversationList), nameof(ShowConversationPane),
        nameof(ShowConversation), nameof(ShowEmptyConversation), nameof(ShowNoConversations), nameof(CanSubmit),
        nameof(HasFileRetry), nameof(CanRetryFile), nameof(IsCallConversationOpen), nameof(ConversationListSelection),
        nameof(ShowInlineCallScreen), nameof(ReadReceiptsLabel))]
    public partial DirectConversationOverview? Selected { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowConversationList), nameof(ShowConversationPane),
        nameof(IsCallConversationOpen), nameof(ShowInlineCallScreen))]
    public partial bool IsCompact { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowConversationList), nameof(ShowConversationPane),
        nameof(IsCallConversationOpen), nameof(ShowInlineCallScreen))]
    private partial bool IsCompactConversationOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSubmit))]
    public partial string Draft { get; set; } = string.Empty;
    [ObservableProperty]
    public partial string Search { get; set; } = string.Empty;
    [ObservableProperty] public partial string Error { get; private set; } = string.Empty;
    [ObservableProperty] public partial object? ActionErrorEvent { get; private set; }
    [ObservableProperty] public partial object? HistoryErrorEvent { get; private set; }
    [ObservableProperty] public partial object? StorageWarningEvent { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyConversation), nameof(ShowEmptyHistory),
        nameof(CanReloadHistory))]
    public partial string HistoryError { get; private set; } = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoConversations), nameof(ShowConversationListWarning),
        nameof(HasStorageWarningInConversationPane))]
    public partial bool HasStorageWarning { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSubmit), nameof(CanSaveEdit), nameof(CanDeleteMessage), nameof(CanEditMessage),
        nameof(CanOfferDraft), nameof(CanRetryFile))]
    public partial bool IsBusy { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoConversations), nameof(ShowEmptyConversation),
        nameof(ShowEmptyHistory), nameof(ShowConversationListError),
        nameof(ShowConversationListWarning), nameof(ShowConversationFilterEmpty), nameof(ShowConversationRows))]
    public partial bool IsLoading { get; private set; } = true;
    [ObservableProperty] public partial bool IsSearchOpen { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDeleteConfirmationVisible), nameof(ShowConversation), nameof(ShowEmptyConversation),
        nameof(ShowNoConversations), nameof(IsCallConversationOpen), nameof(ShowInlineCallScreen),
        nameof(ShowConversationList), nameof(ShowConversationPane))]
    public partial DirectConversationOverview? ConversationToDelete { get; private set; }
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenCallConversationCommand))]
    public partial bool IsDeletingConversation { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEditing), nameof(CanSaveEdit), nameof(CanDeleteMessage))]
    private partial DirectMessageRow? EditingMessage { get; set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveEdit))]
    public partial string EditText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReplying), nameof(CanSubmit))]
    private partial Guid? ReplyingTo { get; set; }

    [ObservableProperty]
    public partial TextValue ReplyPreview { get; private set; } = TextValue.Resource("ReplyUnavailable");
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnread), nameof(UnreadLabel))]
    public partial int Unread { get; private set; }

    partial void OnErrorChanged(string value) => ActionErrorEvent = string.IsNullOrEmpty(value) ? null : new object();
    partial void OnHistoryErrorChanged(string value) => HistoryErrorEvent = string.IsNullOrEmpty(value) ? null : new object();
    partial void OnHasStorageWarningChanged(bool value) => StorageWarningEvent = value ? new object() : null;

    public bool HasConversation => Selected is not null;
    public bool IsDeleteConfirmationVisible => ConversationToDelete is not null;
    public bool ShowConversation => HasConversation && !IsDeleteConfirmationVisible;
    public bool ShowConversationPane => !IsCompact || IsDeleteConfirmationVisible ||
                                        (IsCompactConversationOpen && HasConversation);
    public bool ShowConversationList => !IsCompact || !ShowConversationPane;
    public bool ShowEmptyConversation => !HasConversation && !IsDeleteConfirmationVisible &&
                                         CanShowEmptyState && !ShowConversationListError && VisibleConversations.Count > 0;
    public bool IsEditing => EditingMessage is not null;
    public bool CanDeleteMessage => CanCompose && !IsEditing && !IsBusy;
    public bool CanEditMessage => CanCompose && !IsBusy;
    public TextValue EditKeyboardHint => TextValue.Resource("MessageEditKeyboardHint",
        ShortcutBindings.GetDisplay(ShortcutAction.SaveOrSubmit), ShortcutBindings.GetDisplay(ShortcutAction.Dismiss));
    public bool CanSaveEdit => IsEditing && CanCompose && !IsBusy && !string.IsNullOrWhiteSpace(EditText);
    public bool IsReplying => ReplyingTo is not null;
    public bool ShowEmptyHistory => CanShowEmptyState && !_projectingHistory && Messages.Count == 0;
    private bool CanShowEmptyState => !IsLoading && string.IsNullOrEmpty(HistoryError);
    public bool HasUnread => Unread > 0;
    public string UnreadLabel => Unread > 99 ? "99+" : Unread.ToString();
    private static bool HasLostAccess(DirectConversationOverview conversation) =>
        conversation.Blocked || conversation.KeyChanged || conversation.ActivationRequired;

    public bool CanCompose => Selected is { Connected: true } current && !HasLostAccess(current);
    public bool ShowComposeWarning => Selected is { Connected: true } && !CanCompose;
    public bool ShowFileDrafts => Selected is { Connected: true } && FileDrafts.Count > 0;
    public bool CanSubmit => CanCompose && !IsBusy && !string.IsNullOrWhiteSpace(Draft);
    public bool CanReloadHistory => !_service.HasInitialLoadFailed;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTransfer), nameof(IsFileOffered), nameof(IsFileActive), nameof(FileProgress),
        nameof(IsFileFinalizing),
        nameof(TransferLabel), nameof(HasFileRetry), nameof(CanRetryFile), nameof(IsTransferPending),
        nameof(IsTransferError), nameof(IsTransferNotice), nameof(CanOfferDraft),
        nameof(ShowGroupTransfer), nameof(ShowTransferStatus), nameof(CanAcceptFiles),
        nameof(GroupProgressText), nameof(GroupSpeedText), nameof(ShowSpeed), nameof(IsDirectTransferRunning),
        nameof(RetryFileLabel))]
    public partial DirectFileOverview? ActiveTransfer { get; private set; }

    [ObservableProperty] public partial IReadOnlyList<DirectSavedFileRow> SavedFiles { get; private set; } = [];

    [RelayCommand]
    private void DismissError() => Error = string.Empty;

    public bool HasTransfer => ActiveTransfer is not null;
    public bool IsFileOffered => ActiveTransfer is { State: DirectFileState.Offered };
    public bool IsFileActive => ActiveTransfer is { State: DirectFileState.Waiting or DirectFileState.Connecting or DirectFileState.Transferring };
    private static bool IsPending(DirectFileState state) => state is DirectFileState.Offered or
        DirectFileState.Waiting or DirectFileState.Connecting or DirectFileState.Transferring;
    private static bool IsFailure(DirectFileState state) => state is DirectFileState.Failed or
        DirectFileState.AccessLost or DirectFileState.StorageFull or DirectFileState.FileInvalid;
    public bool IsTransferPending => ActiveTransfer is { } transfer && IsPending(transfer.State);
    public bool IsTransferError => ActiveTransfer is { } transfer && IsFailure(transfer.State);
    public bool IsTransferNotice => ActiveTransfer?.State is DirectFileState.Cancelled or DirectFileState.Declined;
    public bool HasFileRetry => ActiveTransfer is { Incoming: false } transfer &&
        transfer.Conversation == Selected?.Key && !IsPending(transfer.State) && RetryPaths(transfer).Any();
    public bool CanRetryFile => HasFileRetry && CanCompose && !IsBusy;
    public bool IsFileFinalizing => ActiveTransfer is { State: DirectFileState.Transferring } file && file.Bytes == file.Size;
    public double FileProgress => ActiveTransfer?.Size is > 0 ?
        Math.Clamp(100d * ActiveTransfer.Bytes / ActiveTransfer.Size, 0d, 100d) : 0d;
    public TextValue TransferLabel
    {
        get
        {
            if (ActiveTransfer is not { } file) return string.Empty;
            if (file.Files.Count > 0) return GroupLabel(file);
            var key = IsFileFinalizing
                ? file.Incoming ? "DirectMessagesFile_Saving" : "DirectMessagesFile_AwaitingReceipt"
                : $"DirectMessagesFile_{file.State}";
            return TextValue.Resource(key, file.Name, file.Size.ToString("N0"));
        }
    }
    public TextValue ServerLabel => TextValue.Format(TextValue.Resource("DirectMessagesVia"), Selected?.ServerName ?? "");
    public string VerificationEmoji => Selected?.Emoji ?? string.Empty;
    public bool CanVerifySelected => Selected is { Connected: true, Emoji.Length: > 0, FullFingerprint.Length: > 0 };
    public TextValue MuteLabel => TextValue.Resource(Selected is { Muted: true } ? "DirectMessagesUnmute" : "DirectMessagesMute");
    public TextValue ReadReceiptsLabel => TextValue.Resource(Selected is { SendReadReceipts: true }
        ? "DirectMessagesDisableReceipts" : "DirectMessagesEnableReceipts");
    public TextValue BlockLabel => TextValue.Resource(Selected is { Blocked: true } ? "DirectMessagesUnblock" : "DirectMessagesBlock");

    internal void SetVisible(bool visible)
    {
        _visible = visible;
        RefreshCallPlacement();
        if (!visible)
        {
            _openingUnread = null;
            ConversationVersion++;
            CancelNavigation();
            CancelDeleteConfirmation();
            return;
        }
        RefreshHistory(opening: true);
        CaptureUnreadBoundary();
        MarkSelectedConversationRead();
    }

    private bool IsConversationOpen(DirectConversationKey key) =>
        _visible && ShowConversationPane && ShowConversation && Selected?.Key == key;

    internal bool IsViewingConversation(DirectConversationKey key) =>
        IsConversationOpen(key) && !IsInlineCallFullscreen;

    internal void BackToConversations()
    {
        ConversationVersion++;
        CancelNavigation();
        IsCompactConversationOpen = false;
        _openingUnread = null;
    }

    [RelayCommand]
    private async Task OpenListedConversationAsync(DirectConversationRow? conversation)
    {
        if (conversation is null || IsDeleteConfirmationVisible ||
            Conversations.FirstOrDefault(item => item.Key == conversation.Key) is not { } current) return;
        var navigation = BeginNavigation();
        if (!await ConfirmLeavingEditAsync(current.Key, () => IsCurrentNavigationRequest(navigation) &&
                !IsDeleteConfirmationVisible && Conversations.Any(item => item.Key == current.Key))) return;
        var refreshed = Conversations.FirstOrDefault(item => item.Key == current.Key);
        if (refreshed is null) return;
        if (Selected?.Key == refreshed.Key) CancelNavigation();
        Selected = refreshed;
        RevealSelectedConversation();
    }

    private void RevealSelectedConversation()
    {
        CaptureUnreadBoundary();
        IsCompactConversationOpen = Selected is not null;
        MarkSelectedConversationRead();
    }

    internal void MarkSelectedConversationRead()
    {
        if (Selected is { Unread: > 0 } selection && IsViewingConversation(selection.Key))
            _ = MarkReadAsync(selection.Key);
    }

    partial void OnIsCompactChanged(bool value)
    {
        if (!value) CaptureUnreadBoundary();
        MarkSelectedConversationRead();
    }

    partial void OnConversationToDeleteChanged(DirectConversationOverview? value)
    {
        if (value is null) MarkSelectedConversationRead();
    }

    internal async Task<bool> OpenAsync(ServerContext context, Guid peerId, string name,
        Func<bool> contextIsCurrent, ConfirmNavigation? confirmNavigation = null)
    {
        var navigationVersion = BeginNavigation();
        var key = new DirectConversationKey(context.InstanceId, context.UserId, peerId);
        _openingConversation = key;
        try
        {
            if (!IsCurrentNavigation()) return false;
            var opened = await RunAsync(() => _service.OpenAsync(context, peerId, name, _lifetime),
                canApplyError: IsCurrentNavigation);
            if (!IsCurrentNavigation()) return false;
            // The local conversation is created before the peer request. A failed lookup can
            // still leave a usable conversation, but never select an inaccessible one.
            var error = Error;
            var selected = await SelectAsync(key, navigationVersion, IsCurrentNavigation, confirmNavigation,
                requireAccessible: !opened);
            if (!opened && selected && IsCurrentNavigation() && Selected?.Key == key && error.Length > 0)
                Error = error;
            return selected;
        }
        finally
        {
            if (navigationVersion == Volatile.Read(ref _navigationVersion)) _openingConversation = null;
        }

        bool IsCurrentNavigation() => IsCurrentNavigationRequest(navigationVersion, contextIsCurrent);
    }

    internal async Task<bool> SelectAsync(DirectConversationKey key, ConfirmNavigation? confirmNavigation = null)
    {
        var navigationVersion = BeginNavigation();
        return await SelectAsync(key, navigationVersion,
            () => IsCurrentNavigationRequest(navigationVersion), confirmNavigation,
            requireAccessible: false);
    }

    private async Task<bool> SelectAsync(DirectConversationKey key, long navigationVersion,
        Func<bool> isCurrentNavigation, ConfirmNavigation? confirmNavigation,
        bool requireAccessible)
    {
        await RefreshAsync(isCurrentNavigation);
        if (!isCurrentNavigation()) return false;
        bool CanSelect() => isCurrentNavigation() && Conversations.Any(item => item.Key == key &&
            (!requireAccessible || item.Connected && !HasLostAccess(item)));
        if (!await ConfirmLeavingEditAsync(key, CanSelect, confirmNavigation)) return false;
        _applyingNavigationVersion = navigationVersion;
        try
        {
            Selected = Conversations.FirstOrDefault(item => item.Key == key);
            RevealSelectedConversation();
        }
        finally
        {
            _applyingNavigationVersion = 0;
        }

        return isCurrentNavigation();
    }

    internal Task MarkReadAsync(DirectConversationKey key) => RunAsync(() => _service.ReadAsync(key, _lifetime), false);

    partial void OnSelectedChanged(DirectConversationOverview? oldValue, DirectConversationOverview? newValue)
    {
        RefreshSelectedAvatars();
        var selectionChanged = oldValue?.Key != newValue?.Key;
        if (selectionChanged)
        {
            if (oldValue is not null && string.IsNullOrWhiteSpace(Draft) && FileDrafts.Count == 0)
                _drafts.ClearReply(oldValue.Key);
            ConversationVersion++;
            ActiveTransfer = null;
            _fileDraftStore.Select(newValue?.Key);
        }
        if (newValue is not null && HasLostAccess(newValue))
        {
            _fileDraftStore.RemoveConversation(newValue.Key);
            _drafts.Remove(newValue.Key);
            if (!selectionChanged)
            {
                Draft = string.Empty;
                ReplyingTo = null;
                ClearEdit();
            }
        }
        else if (!selectionChanged && EditingMessage is { } editing)
            editing.Editor = newValue?.Connected == true ? this : null;
        OnPropertyChanged(nameof(CanCallSelected));
        if (_updating || !selectionChanged) return;
        if (_applyingNavigationVersion != Volatile.Read(ref _navigationVersion)) BeginNavigation();
        ClearEdit();
        _openingUnread = null;
        CloseSearch();
        Error = string.Empty;
        HistoryError = string.Empty;
        Draft = newValue is null ? string.Empty : _drafts.Read(newValue.Key);
        ReplyingTo = newValue is null ? null : _drafts.ReplyTo(newValue.Key);
        RefreshHistory();
    }

    partial void OnDraftChanged(string value)
    {
        if (Selected is { } selected) _drafts.Save(selected.Key, value);
    }

    internal event Action? MessageSubmitted;

    [RelayCommand]
    private async Task SubmitAsync()
    {
        if (!CanSubmit || Selected is not { } selection) return;
        var version = ConversationVersion;
        var draftAtSubmit = Draft;
        var draftRevision = DraftRevision;
        var reply = ReplyingTo;
        if (!await RunAsync(() => _service.SendAsync(selection.Key, DirectOperationKind.Message,
                Guid.Empty, draftAtSubmit.Trim(), true, _lifetime, reply))) return;
        CompleteSubmission(selection.Key, version, draftRevision);
    }

    internal void CompleteSubmission(DirectConversationKey key, long version, long draftRevision)
    {
        if (_drafts.ClearSubmissionIfCurrent(key, draftRevision) && Selected?.Key == key)
        {
            ReplyingTo = null;
            Draft = string.Empty;
        }
        if (Selected?.Key == key)
        {
            // A synced message from another installation has the same author, but no local submission.
            if (version == ConversationVersion && IsViewingConversation(key)) MessageSubmitted?.Invoke();
        }
    }

    [RelayCommand]
    private void Reply(DirectMessageRow? item)
    {
        if (item is not { CanChange: true } || !CanCompose || Selected is not { } selection ||
            !Messages.Contains(item)) return;
        _drafts.SetReply(selection.Key, item.Id);
        ReplyingTo = item.Id;
        UpdateReplyPreview();
    }

    [RelayCommand]
    private void CancelReply()
    {
        if (Selected is { } selection) _drafts.ClearReply(selection.Key);
        ReplyingTo = null;
        UpdateReplyPreview();
    }

    private void UpdateReplyPreview() =>
        ReplyPreview = Messages.FirstOrDefault(row => row.Id == ReplyingTo)?.Summary ?? TextValue.Resource("ReplyUnavailable");

    [RelayCommand]
    private async Task EditAsync(DirectMessageRow? item)
    {
        if (item is not { IsOwn: true, CanChange: true } || !CanCompose || IsBusy ||
            !Messages.Contains(item)) return;
        if (ReferenceEquals(EditingMessage, item)) return;
        var key = Selected?.Key;
        if (!await ConfirmLeavingEditAsync(null, () => Selected?.Key == key && CanCompose && !IsBusy &&
                item.CanChange && Messages.Contains(item))) return;
        _editOriginalText = item.Text;
        EditText = _editOriginalText;
        EditingMessage = item;
    }

    private async Task<bool> ConfirmLeavingEditAsync(DirectConversationKey? destination, Func<bool> isCurrent,
        ConfirmNavigation? confirmNavigation = null)
    {
        await UnsavedChangesPrompt.WaitForSavesAsync(SaveEditCommand);
        if (!isCurrent()) return false;
        var editor = EditingMessage;
        var revision = _editRevision;
        var losingEdit = HasUnsavedEdit && (destination is null || Selected?.Key != destination);
        if (confirmNavigation is not null)
            return await confirmNavigation(losingEdit ? [new ChangedSection(TextValue.Resource("UnsavedMessageEdit"))] : [],
                () => isCurrent() && ReferenceEquals(EditingMessage, editor) && _editRevision == revision);
        if (!losingEdit) return true;
        return await UnsavedChanges.ConfirmAsync(TextValue.Resource("UnsavedMessageEdit"), this) &&
               isCurrent() && ReferenceEquals(EditingMessage, editor) && _editRevision == revision;
    }

    partial void OnEditTextChanged(string value) => ++_editRevision;

    partial void OnEditingMessageChanged(DirectMessageRow? oldValue, DirectMessageRow? newValue)
    {
        ++_editRevision;
        oldValue?.Editor = null;
        newValue?.Editor = this;
    }

    [RelayCommand]
    private async Task SaveEditAsync()
    {
        if (!CanSaveEdit || Selected is not { } selection || EditingMessage is not { } row) return;
        var submitted = EditText;
        var revision = _editRevision;
        if (await RunAsync(() => _service.SendAsync(selection.Key, DirectOperationKind.Edit, row.Id,
                submitted.Trim(), true, _lifetime)) && Selected?.Key == selection.Key &&
            ReferenceEquals(EditingMessage, row) && _editRevision == revision) ClearEdit();
    }

    private void ClearEdit()
    {
        UnsavedChanges.CancelFor(this);
        EditingMessage = null;
        EditText = string.Empty;
        _editOriginalText = string.Empty;
    }

    [RelayCommand]
    private async Task CancelEditAsync()
    {
        if (IsBusy) return;
        if (await ConfirmLeavingEditAsync(null, () => !IsBusy)) ClearEdit();
    }

    [RelayCommand]
    private async Task DeleteAsync(DirectMessageRow? item)
    {
        if (item is not { IsOwn: true, CanChange: true } || !CanCompose || IsBusy ||
            Selected is not { } selection || !Messages.Contains(item)) return;
        await RunAsync(() => _service.SendAsync(selection.Key, DirectOperationKind.Delete, item.Id, string.Empty, true,
            _lifetime));
    }

    internal Task ToggleReactionAsync(DirectMessageRow row, string emoji) =>
        Selected is { } selection && Messages.Contains(row)
            ? ReactAsync(row.Id, selection.Key, ConversationVersion, Volatile.Read(ref _navigationVersion),
                emoji, _lifetime)
            : Task.CompletedTask;

    internal (EmojiPickerViewModel Picker, Action<string> ApplyReaction)? CreateReactionPicker(Guid messageId,
        CancellationToken pickerLifetime)
    {
        if (!_visible || _lifetime.IsCancellationRequested || pickerLifetime.IsCancellationRequested ||
            !CanCompose || Selected is not { } selection ||
            !Messages.Any(row => row.Id == messageId && row.CanChange)) return null;

        var conversation = selection.Key;
        var contextVersion = ConversationVersion;
        var navigationVersion = Volatile.Read(ref _navigationVersion);
        return (new EmojiPickerViewModel(),
            emoji => _ = ReactAsync(messageId, conversation, contextVersion, navigationVersion, emoji, pickerLifetime));
    }

    private Task ReactAsync(Guid messageId, DirectConversationKey conversation, long contextVersion,
        long navigationVersion, string emoji, CancellationToken pickerLifetime)
    {
        if (FindReactionMessage() is not { CanChange: true }) return Task.CompletedTask;
        return RunAsync(() => _service.ToggleReactionAsync(conversation, messageId, emoji, _lifetime),
            canApplyError: () => FindReactionMessage() is not null);

        DirectMessageRow? FindReactionMessage() =>
            _visible && !_lifetime.IsCancellationRequested && !pickerLifetime.IsCancellationRequested &&
            CanCompose && Selected?.Key == conversation &&
            contextVersion == ConversationVersion && navigationVersion == Volatile.Read(ref _navigationVersion)
                ? Messages.FirstOrDefault(row => row.Id == messageId)
                : null;
    }

    [RelayCommand]
    private async Task ToggleReadReceiptsAsync()
    {
        if (Selected is { } selection)
            await RunAsync(() => _service.AllowReadReceiptsAsync(selection.Key, !selection.SendReadReceipts, _lifetime));
    }

    [RelayCommand]
    private async Task ToggleMuteAsync()
    {
        if (Selected is { } selection) await RunAsync(() => _service.MuteAsync(selection.Key, !selection.Muted, _lifetime));
    }

    [RelayCommand]
    private async Task ToggleBlockAsync()
    {
        if (Selected is { } selection) await RunAsync(() => _service.BlockAsync(selection.Key, !selection.Blocked, _lifetime));
    }

    [RelayCommand]
    private async Task VerifyAsync(DirectConversationOverview? compared)
    {
        if (compared is not { Emoji.Length: > 0, FullFingerprint: { } fingerprint } ||
            !CanVerifySelected || !IsCurrentVerification(compared)) return;
        await RunAsync(() => _service.VerifyFingerprintAsync(compared.Key, fingerprint, _lifetime));
    }

    internal bool IsCurrentVerification(DirectConversationOverview compared) =>
        IsViewingConversation(compared.Key) && Selected?.FullFingerprint == compared.FullFingerprint;

    [RelayCommand]
    private async Task ActivateAsync()
    {
        if (Selected is { } selection) await RunAsync(() => _service.ActivateAsync(selection.Key, _lifetime));
    }

    [RelayCommand]
    private async Task RejectFileAsync()
    {
        if (Selected is { } selection && ActiveTransfer is { } transfer)
            await RunAsync(() => _service.CancelFileAsync(selection.Key, transfer.Id, true, _lifetime));
    }

    [RelayCommand]
    private async Task CancelFileAsync()
    {
        if (Selected is { } selection && ActiveTransfer is { } transfer)
            await RunAsync(() => _service.CancelFileAsync(selection.Key, transfer.Id, false, _lifetime));
    }

    [RelayCommand]
    private async Task RetryFileAsync()
    {
        if (!CanRetryFile || ActiveTransfer is not { } transfer) return;
        var paths = RetryPaths(transfer).ToArray();
        await RunAsync(() => _service.OfferFilesAsync(transfer.Conversation, paths, _lifetime));
    }

    private void ScheduleRefresh()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            if (!_lifetime.IsCancellationRequested) _ = RefreshAsync();
        });
    }

    internal void ApplyTransfer(DirectConversationKey key, DirectFileOverview? transfer)
    {
        _fileDraftStore.UpdateOffer(key, transfer);
        // Count down in the background while keeping the result available for file retries.
        if (transfer is not null && !IsPending(transfer.State))
            StatusLifetime.For(transfer, IsFailure(transfer.State), StatusCategory.Ordinary);
        if (Selected?.Key == key) ActiveTransfer = transfer;
    }

    private void ScheduleTransferRefresh(DirectConversationKey key) => Dispatcher.UIThread.Post(() =>
    {
        if (!_lifetime.IsCancellationRequested)
            ApplyTransfer(key, _service.Transfer(key));
    });

    private async Task RefreshAsync(Func<bool>? isCurrent = null)
    {
        try
        {
            var choices = await _service.ConversationsAsync(_lifetime);
            if (isCurrent?.Invoke() == false) return;
            HasStorageWarning = _service.StorageWarnings.Count > 0;
            var sorted = choices.OrderByDescending(item => item.Unread > 0).ThenBy(item => item.DisplayName, StringComparer.CurrentCulture)
                .ThenBy(item => item.ServerName, StringComparer.CurrentCulture).ToArray();
            foreach (var inaccessible in sorted.Where(item => item.Key != Selected?.Key && HasLostAccess(item)))
            {
                _fileDraftStore.RemoveConversation(inaccessible.Key);
                _drafts.Remove(inaccessible.Key);
            }
            var key = Selected?.Key;
            var nextSelection = sorted.FirstOrDefault(item => item.Key == key);
            if (key is not null && nextSelection is null) Selected = null;
            _updating = true;
            try
            {
                if (!Conversations.SequenceEqual(sorted))
                {
                    Conversations = sorted;
                    Selected = nextSelection;
                }
                Unread = choices.Sum(item => item.Unread);
            }
            finally { _updating = false; }
            if (isCurrent?.Invoke() != false)
            {
                ConversationListFailed = false;
                HistoryError = string.Empty;
                RefreshHistory();
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _logger?.WriteSafeFailure(exception, "DirectMessageList");
            if (isCurrent?.Invoke() != false) ConversationListFailed = true;
        }
        finally { IsLoading = false; }
    }

    private void RefreshHistory(bool opening = false)
    {
        if (!_visible && Selected is not null)
        {
            if (Selected.Key != _historyKey) ApplyHistory(null, default);
            return;
        }
        try
        {
            var selection = Selected;
            var snapshot = selection is null ? default : _service.MessageHistory(selection.Key);
            ApplyHistory(selection, snapshot, opening);
            if (Selected is { } active) ApplyTransfer(active.Key, _service.Transfer(active.Key));
            SavedFiles = Selected is { } files
                ? _service.SavedFiles(files.Key).OrderByDescending(file => file.SavedUtc)
                    .Select(file => new DirectSavedFileRow(file)).ToArray()
                : [];
            HistoryError = string.Empty;
        }
        catch (Exception exception)
        {
            if (Selected?.Key != _historyKey) ApplyHistory(null, default);
            _logger?.WriteSafeFailure(exception, "DirectMessageHistory");
            HistoryError = Strings.Get("DirectMessagesHistoryError");
        }
    }

    private Task<bool> RunAsync(Func<Task> action, bool showProgress = true,
        Func<bool>? canApplyError = null) => _actions.RunAsync(action, showProgress, canApplyError);

    private long BeginNavigation()
    {
        _openingConversation = null;
        return Interlocked.Increment(ref _navigationVersion);
    }

    internal void CancelNavigation() => BeginNavigation();

    private bool IsCurrentNavigationRequest(long version, Func<bool>? contextIsCurrent = null) =>
        !_lifetime.IsCancellationRequested && version == Volatile.Read(ref _navigationVersion) &&
        contextIsCurrent?.Invoke() != false;

    [RelayCommand]
    private void RequestDeleteConversation(DirectConversationOverview? conversation)
    {
        if (conversation is null || IsDeleteConfirmationVisible) return;
        Error = string.Empty;
        ConversationToDelete = conversation;
    }

    [RelayCommand]
    private void CancelDeleteConfirmation()
    {
        if (!IsDeletingConversation) ConversationToDelete = null;
    }

    [RelayCommand]
    private async Task ReloadHistoryAsync()
    {
        if (!CanReloadHistory) return;
        HistoryError = string.Empty;
        IsLoading = true;
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task ConfirmDeleteConversationAsync()
    {
        if (ConversationToDelete is not { } conversation || IsDeletingConversation) return;

        IsDeletingConversation = true;
        try
        {
            await _service.DeleteConversationsAsync([conversation.Key], _lifetime);
            await RefreshAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _logger?.WriteSafeFailure(exception, "DirectMessageDeleteConversation");
            Error = Strings.Get("DirectMessagesDeleteChatFailed");
        }
        finally
        {
            ConversationToDelete = null;
            IsDeletingConversation = false;
        }
    }

    private void OnConversationDeleted(DirectConversationKey key) => Dispatcher.UIThread.Post(() =>
    {
        if (_openingConversation == key) CancelNavigation();
        if (Selected?.Key == key) Selected = null;
        if (ConversationToDelete?.Key == key) CancelDeleteConfirmation();

        _fileDraftStore.RemoveConversation(key);
        _drafts.Remove(key);
    });

    public void Dispose()
    {
        _disposed = true;
        UnsavedChanges.CancelFor(this);
        _visible = false;
        ConversationVersion++;
        ClearFilePicker();
        _fileDraftStore.ClearDrafts();
        _fileDraftStore.ClearOffers();
        ClearAvatarDirectories();
        _service.CallChanged -= OnCallChanged;
        if (CallVideo is not null) CallVideo.PropertyChanged -= OnCallVideoChanged;
        _service.Changed -= ScheduleRefresh;
        _service.TransferChanged -= ScheduleTransferRefresh;
        _service.ConversationDeleted -= OnConversationDeleted;
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ShowInlineCallScreen):
                OnPropertyChanged(nameof(IsInlineCallExpanded));
                OnPropertyChanged(nameof(IsInlineCallFullscreen));
                break;
            case nameof(ConversationFilter):
                RefreshConversationFilter();
                break;
            case nameof(Search):
                OnPropertyChanged(nameof(HasSearchQuery));
                UpdateSearchResults();
                break;
        }

        base.OnPropertyChanged(e);
    }
}

/// <summary>Shows transfer results without exposing a device-local path to another installation.</summary>
public sealed class DirectSavedFileRow(DirectMessageSavedFile file)
{
    public TextValue Summary => TextValue.Format(TextValue.Resource($"DirectMessagesFile_{file.Result}"),
        file.FileName, file.FileSize.ToString("N0"));
    public bool HasDevice => !string.IsNullOrWhiteSpace(file.AcceptedDeviceName);
    public TextValue AcceptedBy => TextValue.Format(TextValue.Resource("DirectMessagesFileAcceptedBy"),
        file.AcceptedDeviceName ?? "");
    public bool MissingOnDevice => file.MissingOnDevice;
}
