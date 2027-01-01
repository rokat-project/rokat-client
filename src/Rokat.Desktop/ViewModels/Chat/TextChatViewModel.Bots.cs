using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Composes explicitly addressed bot commands in the ordinary chat input.</summary>
public sealed partial class TextChatViewModel
{
    private CancellationTokenSource? _botCommandLifetime;
    private IReadOnlyList<BotCommandCatalogEntryDto> _botCommandCatalog = [];
    private Guid? _botCommandChannel;
    private Task? _botCatalogLoad;
    private readonly BotComposerState _botComposer = new();
    public ObservableCollection<BotCommandChoice> BotCommandChoices { get; } = [];

    public BotCommandInput BotInput
    {
        get
        {
            if (field is not null) return field;
            field = new BotCommandInput();
            field.PropertyChanged += OnBotInputChanged;
            return field;
        }
    }

    private readonly HashSet<Guid> _botConsentedFiles = [];
    private string? _botAutomaticSelectedText;
    [ObservableProperty] public partial bool BotIncludeTargetMessage { get; set; }
    [ObservableProperty] public partial bool BotIncludeTargetUser { get; set; }
    [ObservableProperty] public partial bool BotShareLocale { get; set; }
    [ObservableProperty] public partial bool BotShareTimeZone { get; set; }
    [ObservableProperty] public partial string BotSelectedText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool BotAllowSelectedTextPublication { get; set; }
    [ObservableProperty] public partial bool BotAllowSelectedFilePublication { get; set; }
    [ObservableProperty] public partial bool BotAllowSelectedFileTransfer { get; set; }
    [ObservableProperty] public partial bool IsBotCommandOpen { get; private set; }
    [ObservableProperty] public partial bool IsBotCommandBusy { get; private set; }
    [ObservableProperty] public partial bool IsBotCommandChoicesLoading { get; private set; }
    [ObservableProperty] public partial bool IsBotAdditionalExpanded { get; set; }
    [ObservableProperty] public partial bool BotResponsePublic { get; set; }
    [ObservableProperty] public partial string BotCommandSearch { get; set; } = string.Empty;
    [ObservableProperty] public partial TextValue BotCommandError { get; private set; } = string.Empty;
    [ObservableProperty] public partial BotCommandChoice? SelectedBotCommand { get; set; }

    public bool CanUseBotCommands => CanCompose && SelectedSummary?.Type is ChannelType.Text or ChannelType.ForumPost &&
                                     _coordinator.Snapshot?.ServerInfo is { BotSchemaVersion: 1 } info &&
                                     info.Capabilities.Contains("bots", StringComparer.Ordinal);

    public bool HasBotAttachmentInput => DraftAttachments.Count > 0 || BotCommandFields.Any(input => input.HasFiles);
    public bool ShowBotFileConsent => HasSelectedBotCommand && HasBotAttachmentInput;
    public bool HasBotSelectedText => !string.IsNullOrWhiteSpace(BotSelectedText);
    public bool CanRetryBotCommands => HasBotCommandError && !HasSelectedBotCommand;
    public bool HasBotCommandError => !TextValue.IsEmpty(BotCommandError);

    public bool HasNoBotCommands => BotCommandChoices.Count == 0 && !IsBotCommandBusy && !HasBotCommandError &&
                                    SelectedBotCommand is null;

    public TextValue BotCommandEmptyText => TextValue.Resource(string.IsNullOrWhiteSpace(BotCommandSearch)
        ? "BotNoCommands"
        : "BotNoMatchingCommands");

    public bool HasSelectedBotCommand => SelectedBotCommand is not null;
    public bool HasOfflineBotCommand => SelectedBotCommand is { Source.Online: false };
    public bool ShowBotCommandChoices => IsBotCommandOpen && SelectedBotCommand is null;
    public bool CanMakeBotResponsePublic => SelectedBotCommand?.Source.CanRespondPublicly == true;

    public bool CanInvokeBotCommand => CanUseBotCommands && !IsBotCommandBusy &&
                                       SelectedBotCommand is { Source.Online: true } &&
                                       (!HasBotAttachmentInput || CanAttachFiles && BotAllowSelectedFileTransfer);

    private void OnBotCommandErrorChanged()
    {
        OnPropertyChanged(nameof(HasBotCommandError));
        OnPropertyChanged(nameof(CanRetryBotCommands));
        OnPropertyChanged(nameof(HasNoBotCommands));
    }

    partial void OnBotAllowSelectedFileTransferChanged(bool value)
    {
        _botConsentedFiles.Clear();
        if (value) _botConsentedFiles.UnionWith(SelectedBotFileIds());
        else BotAllowSelectedFilePublication = false;
        RefreshBotCommandPresentation();
    }

    partial void OnBotIncludeTargetMessageChanged(bool value)
    {
        if (!value)
        {
            if (_botAutomaticSelectedText is { } automatic && BotSelectedText == automatic)
                BotSelectedText = string.Empty;
            _botAutomaticSelectedText = null;
            return;
        }

        if (ReplyTarget is not { IsTransientBot: false, IsDeleted: false } target ||
            target.Message.ChannelId != SelectedSummary?.Id || !string.IsNullOrWhiteSpace(BotSelectedText)) return;
        BotSelectedText = target.PlainContent;
        _botAutomaticSelectedText = BotSelectedText;
    }

    partial void OnBotSelectedTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasBotSelectedText));
        if (_botAutomaticSelectedText != value) _botAutomaticSelectedText = null;
    }

    partial void OnIsBotCommandOpenChanged(bool value)
    {
        if (!value) IsBotAdditionalExpanded = false;
    }

    partial void OnSelectedBotCommandChanged(BotCommandChoice? oldValue, BotCommandChoice? newValue)
    {
        IsBotAdditionalExpanded = false;
        if (oldValue is not null && !BotCommandDraft.SameCommand(oldValue, newValue) &&
            Composer.TransientAttachmentChannel is { } channel)
        {
            Composer.ClearTransientAttachments(channel);
            ReplyTarget = null;
        }
        // A fragment prepared before choosing a command belongs to that first choice, not a replacement.
        if (oldValue is not null) ClearBotInvocationContext();
        BotCommandError = string.Empty;
        BotResponsePublic = false;
        BotAllowSelectedFilePublication = false;
        BotAllowSelectedFileTransfer = false;
        BotShareLocale = false;
        BotShareTimeZone = false;
        BotAllowSelectedTextPublication = false;
        if (!_botComposer.IsApplying && newValue is not null)
        {
            _botComposer.Apply(() =>
            {
                BotInput.Value = "";
                Draft = newValue.Route + " ";
            });
        }

        CreateBotCommandFields(newValue);
        RefreshBotCommandPresentation();
    }

    private void OnBotInputChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_botComposer.IsApplying || args.PropertyName != nameof(BotCommandInput.Value) ||
            SelectedBotCommand is not { } selected) return;
        _botComposer.Apply(() => Draft = selected.Route + " " + BotInput.Value);
    }

    private void UpdateBotDraft(string value, bool reveal = true)
    {
        if (SelectedSummary is { } channel)
            _botComposer.ObserveDraft(_coordinator.Context, channel.Id, value);
        if (_botComposer.IsApplying) return;
        var isBotDraft = BotComposerState.ModeFor(value, CanUseBotCommands) == BotComposerMode.Command;
        if (SelectedSummary is { } attachmentChannel)
        {
            if (isBotDraft)
            {
                BeginBotReplyScope(attachmentChannel.Id);
                Composer.BeginTransientAttachments(attachmentChannel.Id);
            }
            else if (_botReplyChannel == attachmentChannel.Id)
            {
                // Editing away the slash must never publish the command's arguments as a message.
                RestoreMessageDraftAfterBotCommand(attachmentChannel.Id);
                IsBotCommandOpen = false;
                return;
            }
        }
        var opening = reveal && isBotDraft && !IsBotCommandOpen;
        if (reveal) IsBotCommandOpen = isBotDraft;
        if (!isBotDraft)
        {
            if (SelectedSummary is { } selectedChannel)
                _botComposer.TryClose(_coordinator.Context, selectedChannel.Id, out _);
            _botComposer.Apply(() =>
            {
                SelectedBotCommand = null;
                BotInput.Value = "";
            });

            RefreshBotCommandPresentation();
            return;
        }

        if (opening || _botCommandChannel != SelectedSummary?.Id || _botCommandLifetime is null)
        {
            _botCatalogLoad = LoadBotCommandsAsync();
            return;
        }

        _botComposer.Apply(() =>
        {
            // An unambiguous full route addresses one installation; short names always require a choice.
            var (selected, arguments, search) = BotCommandDraft.Parse(value, _botCommandCatalog);
            if (!BotCommandDraft.SameCommand(SelectedBotCommand, selected)) SelectedBotCommand = selected;
            BotInput.Value = arguments;
            BotCommandSearch = search;
        });

        RefreshBotCommandPresentation();
    }

    [RelayCommand]
    private void ChooseBotCommand(BotCommandChoice choice)
    {
        SelectedBotCommand = choice;
    }

    [RelayCommand]
    private Task OpenBotCommandsAsync()
    {
        if (!CanUseBotCommands || SelectedSummary is not { } channel) return Task.CompletedTask;
        IsBotCommandOpen = true;
        if (BotComposerState.ModeFor(Draft, CanUseBotCommands) == BotComposerMode.Message)
        {
            Draft = _botComposer.Open(_coordinator.Context, channel.Id, Draft);
        }

        return _botCatalogLoad is { IsCompleted: false } loading ? loading : _botCatalogLoad = LoadBotCommandsAsync();
    }

    [RelayCommand]
    private void ReturnToMessage()
    {
        if (SelectedSummary is not { } channel) return;
        RestoreMessageDraftAfterBotCommand(channel.Id);
        IsBotCommandOpen = false;
    }

    private void RestoreMessageDraftAfterBotCommand(Guid channelId)
    {
        var readable = _coordinator.IsChannelReadable(channelId);
        EndBotReplyScope(channelId, readable);
        Composer.EndTransientAttachments(channelId, readable);
        var text = _botComposer.Close(_coordinator.Context, channelId);
        if (SelectedSummary?.Id == channelId) Draft = text;
        else _coordinator.SetDraft(channelId, text);
    }

    private void RestoreMessageBeforeLeavingBotCommand()
    {
        if ((_botCommandChannel ?? Composer.TransientAttachmentChannel) is not { } channel) return;
        var readable = !_lifetimeToken.IsCancellationRequested && _coordinator.CanRetainChannelDraft(channel);
        EndBotReplyScope(channel, readable);
        Composer.EndTransientAttachments(channel, readable);
        if (!readable)
        {
            _botComposer.TryClose(_coordinator.Context, channel, out _);
            if (SelectedSummary?.Id == channel && BotComposerState.ModeFor(Draft, true) == BotComposerMode.Command)
                Draft = string.Empty;
            else if (BotComposerState.ModeFor(_coordinator.GetDraft(channel) ?? string.Empty, true) == BotComposerMode.Command)
                _coordinator.SetDraft(channel, string.Empty);
            return;
        }
        if (_botComposer.TryClose(_coordinator.Context, channel, out var message))
        {
            if (SelectedSummary?.Id == channel) Draft = message;
            else _coordinator.SetDraft(channel, message);
        }
        else if (BotComposerState.ModeFor(_coordinator.GetDraft(channel) ?? string.Empty, true) == BotComposerMode.Command)
        {
            if (SelectedSummary?.Id == channel) Draft = string.Empty;
            else _coordinator.SetDraft(channel, string.Empty);
        }
    }

    private async Task LoadBotCommandsAsync()
    {
        if (!CanUseBotCommands || SelectedSummary is not { } channel) return;
        if (_botCommandChannel == channel.Id && IsBotCommandBusy) return;
        var previous = _botCommandLifetime;
        _botCommandLifetime = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken);
        previous?.Cancel();
        previous?.Dispose();
        var ct = _botCommandLifetime.Token;
        _botCommandChannel = channel.Id;
        IsBotCommandOpen = true;
        IsBotCommandBusy = true;
        IsBotCommandChoicesLoading = BotCommandChoices.Count == 0;
        BotCommandError = string.Empty;
        try
        {
            var catalog = await _apis.Bots.GetBotCommandsAsync(ServerAddress, _featureAccessToken, channel.Id, ct);
            if (!IsCurrentBotCommandScope(channel.Id, UserId, ct)) return;
            _botCommandCatalog = catalog;
            FilterBotCommands();
            UpdateBotDraft(Draft, IsBotCommandOpen);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            if (IsCurrentBotCommandScope(channel.Id, UserId, ct)) ShowBotCommandError(exception);
        }
        finally
        {
            if (IsCurrentBotCommandScope(channel.Id, UserId, ct))
            {
                IsBotCommandBusy = false;
                IsBotCommandChoicesLoading = false;
            }
        }
    }

    [RelayCommand]
    private void CloseBotCommands()
    {
        if (SelectedSummary is { } channel &&
            _botComposer.CanDiscardAutomaticSlash(_coordinator.Context, channel.Id, Draft))
            RestoreMessageDraftAfterBotCommand(channel.Id);
        IsBotCommandOpen = false;
    }

    [RelayCommand]
    private async Task InvokeBotCommandAsync()
    {
        if (!CanInvokeBotCommand || (HasBotAttachmentInput && !CanAttachFiles) ||
            SelectedBotCommand is not { } selected || SelectedSummary is not { } channel)
        {
            IsBotCommandOpen = true;
            BotCommandError = TextValue.Resource(HasBotAttachmentInput && !CanAttachFiles ? "BotCommandAccessChanged" :
                HasOfflineBotCommand ? "UiOffline" :
                HasBotAttachmentInput && !BotAllowSelectedFileTransfer ? "BotFileTransferConsent" :
                "BotChooseExecutor");
            return;
        }

        if (BotAttempts.Count >= 256)
        {
            BotCommandError = TextValue.Resource("BotTemporaryLimit");
            return;
        }

        if (UsesNativeBotCommandInput && !string.IsNullOrWhiteSpace(BotInput.Value))
        {
            BotCommandError = TextValue.Resource("BotUseNativeFields");
            return;
        }

        if (!BotNativeInputService.TryReadValues(BotCommandFields, out _)) return;
        var fields = BotCommandFields.ToArray();
        var historyToken = _historySelectionLifetime.Token;
        var commandScope = _botCommandLifetime;
        // Replacing a native command draft disposes all of its fields together.
        var draftToken = fields.Length == 0 ? CancellationToken.None : fields[0].LifetimeToken;
        using var nativeScope = CancellationTokenSource.CreateLinkedTokenSource(historyToken, _lifetimeToken,
            draftToken);
        IsBotCommandBusy = true;
        foreach (var field in fields) field.Enabled = false;
        // Native command fields are uploaded before the retryable bot attempt has been created.
        var tracksFileTransfer = fields.Any(field => field.HasFiles);
        if (tracksFileTransfer) BeginBotFileTransfer();
        try
        {
            await NativeInputs.UploadFilesAsync(fields, channel.Id, nativeScope.Token);
            nativeScope.Token.ThrowIfCancellationRequested();
            if (SelectedSummary?.Id != channel.Id || SelectedBotCommand?.Source != selected.Source) return;
            // Draft attachments can still change while native input files are uploading.
            if (HasBotAttachmentInput && (!CanAttachFiles || !BotAllowSelectedFileTransfer)) return;
            BotNativeInputService.TryReadValues(fields, out var parameters);
            var fieldAttachments = BotNativeInputService.AttachmentIds(fields);
            var files = DraftAttachments.ToArray();
            var request = new BotInteractionRequest(Guid.NewGuid(), selected.Source.InstallationId,
                selected.Source.Command.Key,
                channel.Id, UsesNativeBotCommandInput ? string.Empty : BotInput.Value,
                BotResponsePublic && CanMakeBotResponsePublic ? "Public" : "Private",
                fieldAttachments, BotAllowSelectedFilePublication, CreateBotInvocationContext(), parameters,
                BotAllowInputPublication);
            var attempt = NewBotAttempt(request, null, selected.Source.BotProfileId, selected.DisplayName,
                selected.Route);
            ClearBotInvocationContext();
            foreach (var file in files) DraftAttachments.Remove(file);
            RestoreMessageDraftAfterBotCommand(channel.Id);
            IsBotCommandOpen = false;
            BotCommandError = string.Empty;
            await SendBotAttemptAsync(attempt, files);
        }
        catch (OperationCanceledException) when (nativeScope.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!nativeScope.IsCancellationRequested && ReferenceEquals(_botCommandLifetime, commandScope))
                ShowBotCommandError(exception);
        }
        finally
        {
            if (tracksFileTransfer) EndBotFileTransfer();
            if (!historyToken.IsCancellationRequested && !_lifetimeToken.IsCancellationRequested &&
                ReferenceEquals(_botCommandLifetime, commandScope))
                IsBotCommandBusy = false;
            foreach (var field in fields.Where(BotCommandFields.Contains)) field.Enabled = true;
        }
    }

    private void ClearBotInvocationContext()
    {
        BotIncludeTargetMessage = false;
        BotIncludeTargetUser = false;
        BotSelectedText = string.Empty;
        BotAllowSelectedTextPublication = false;
        BotShareLocale = false;
        BotShareTimeZone = false;
    }

    private BotInvocationContextDto? CreateBotInvocationContext()
    {
        var target = ReplyTarget is { IsTransientBot: false, IsDeleted: false } reply &&
                     reply.Message.ChannelId == SelectedSummary?.Id
            ? reply
            : null;
        var context = new BotInvocationContextDto(
            BotIncludeTargetMessage ? target?.Message.MessageId : null,
            BotIncludeTargetUser ? target?.Message.AuthorId : null,
            string.IsNullOrWhiteSpace(BotSelectedText) ? null : BotSelectedText,
            BotShareLocale ? Strings.Culture.Name : null,
            BotShareTimeZone ? TimeZoneInfo.Local.Id : null,
            BotAllowSelectedTextPublication);
        return context == new BotInvocationContextDto() ? null : context;
    }

    private void FilterBotCommands()
    {
        var parts = BotCommandSearch.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        BotCommandChoices.Clear();
        foreach (var entry in _botCommandCatalog.Where(x => parts.All(part =>
                     (new BotCommandChoice(x).Route + " " + x.DisplayName + " " + x.Command.Description)
                     .Contains(part, StringComparison.OrdinalIgnoreCase))))
            BotCommandChoices.Add(new BotCommandChoice(entry));
        RefreshBotCommandPresentation();
    }

    private bool IsCurrentBotCommandScope(Guid channelId, Guid userId, CancellationToken ct)
    {
        return !ct.IsCancellationRequested && !_lifetimeToken.IsCancellationRequested &&
               _botCommandChannel == channelId &&
               SelectedSummary?.Id == channelId && UserId == userId && _coordinator.IsChannelReadable(channelId);
    }

    private void ResetBotCommandScope()
    {
        RestoreMessageBeforeLeavingBotCommand();
        ResetNativeBotInputs();
        ClearBotInvocationContext();
        _botCommandLifetime?.Cancel();
        _botCommandLifetime?.Dispose();
        _botCommandLifetime = null;
        _botCommandChannel = null;
        _botCommandCatalog = [];
        BotCommandChoices.Clear();
        _botComposer.Apply(() =>
        {
            SelectedBotCommand = null;
            BotInput.Value = "";
        });

        BotCommandError = string.Empty;
        IsBotCommandOpen = false;
        IsBotCommandBusy = false;
        IsBotCommandChoicesLoading = false;
        RefreshBotCommandPresentation();
    }

    private void ShowBotCommandError(Exception exception)
    {
        _logger.WriteSafeFailure(exception, "bot command");
        BotCommandError = TextValue.Resource(exception is AppApiException
        {
            ServerCode: "Forbidden" or "BotCommandUnavailable" or "BotInteractionCancelled"
        }
            ? "BotCommandAccessChanged"
            : "BotCommandFailed");
    }

    private IEnumerable<Guid> SelectedBotFileIds() => DraftAttachments.Select(file => file.DraftId)
        .Concat(BotCommandFields.SelectMany(field => field.Files).Select(file => file.DraftId));

    private void RefreshBotCommandPresentation()
    {
        // Consent is for the selected files, not for files added later in the same draft.
        if (BotAllowSelectedFileTransfer && (!_botConsentedFiles.IsSupersetOf(SelectedBotFileIds()) ||
            _botConsentedFiles.Count != 0 && !HasBotAttachmentInput))
        {
            BotAllowSelectedFileTransfer = false; // Also revokes publication and refreshes the controls.
            return;
        }
        foreach (var name in new[]
                 {
                     nameof(CanUseBotCommands), nameof(CanInvokeBotCommand), nameof(CanMakeBotResponsePublic),
                     nameof(HasNoBotCommands), nameof(BotCommandEmptyText), nameof(HasSelectedBotCommand), nameof(CanRetryBotCommands),
                     nameof(HasOfflineBotCommand), nameof(ShowBotCommandChoices), nameof(HasBotAttachmentInput), nameof(ShowBotFileConsent),
                     nameof(HasBotCommandFields), nameof(UsesNativeBotCommandInput)
                 })
            OnPropertyChanged(name);
    }
}
