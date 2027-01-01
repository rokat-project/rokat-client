using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Audio;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;
using Serilog.Events;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Implements notification and participant features of the text chat view model.</summary>
public sealed partial class TextChatViewModel
{
    private string _featureAccessToken = string.Empty;
    private ITextManagementApi _managementApi = null!;
    private INotificationService? _notificationService;
    private TextNotificationPreferences? _notificationPreferences;
    private IEventSoundPlayer? _notificationSound;
    private readonly TextParticipantStore _participantStore = new();
    private CancellationToken FeatureLoadToken => _featureLoads.Token;
    private readonly ChannelFeatureLoads _featureLoads = new();
    private Guid? _featureScope;
    private long _featureVersion;
    private Guid? _notificationSettingsChannel;
    [ObservableProperty] public partial NotificationSettingsViewModel? NotificationSettings { get; private set; }

    public ObservableCollection<ChannelParticipantDto> Participants { get; } = [];

    [ObservableProperty] public partial TextValue ErrorText { get; private set; } = string.Empty;

    [RelayCommand]
    private void DismissError() => ErrorText = string.Empty;

    public TextValue ComposerPlaceholder => SelectedChat is { } channel
        ? TextValue.Format(TextValue.Resource("ChatComposerChannelPlaceholder"), channel.Name)
        : TextValue.Resource("ChatComposerPlaceholder");

    [RelayCommand]
    private void OpenChannelSettings()
    {
        if (SelectedChannelItem is not { IsTextChannel: true, IsSelectable: true } channel) return;
        var channelId = channel.Summary.Id;
        _notificationSettingsChannel = channelId;
        var mode = ResolveChannelNotificationMode(channelId);
        NotificationSettings = new NotificationSettingsViewModel(channel.Summary.Name, mode,
            value => PersistNotificationSettings(channelId, value));
    }

    private TextNotificationMode ResolveChannelNotificationMode(Guid channelId) =>
        _coordinator.IsProfileChannelMuted(channelId)
            ? TextNotificationMode.Nothing
            : _notificationPreferences?.Resolve(ContextKey, channelId, ServerAddress) ??
              TextNotificationMode.MentionsOnly;

    private void RefreshChannelNotificationIndicator(Guid channelId)
    {
        var item = Channels.FirstOrDefault(channel => channel.Summary.Id == channelId && channel.IsTextChannel);
        item?.SetNotificationsOff(ResolveChannelNotificationMode(channelId) == TextNotificationMode.Nothing);
    }

    private void InitializeFeatures(ServerContext context, ITextManagementApi management,
        INotificationService? service,
        TextNotificationPreferences? preferences, IEventSoundPlayer? sound)
    {
        _featureAccessToken = context.SessionToken ??
                              throw new InvalidOperationException("A connected session is required.");
        _managementApi = management;
        _notificationService = service;
        _notificationPreferences = preferences;
        _notificationSound = sound;
    }

    public void SelectChannel(Guid channelId)
    {
        var channel = Channels.FirstOrDefault(x => x.Summary.Id == channelId && x.IsSelectable);
        if (channel is not null) SelectedChannelItem = channel;
    }

    internal void ActivateNotification(TextNotificationActivation activation)
    {
        if (_lifetimeToken.IsCancellationRequested || activation.IsDirectMessage || activation.Context != ContextKey) return;
        NavigationMessenger.Send(new ChatActivationRequested(MessageSource, activation.ChannelId));
    }

    private bool _transportError;
    private string? _errorOwner;

    private static bool IsAccessDenied(Exception exception)
    {
        return exception is
            AppApiException { StatusCode: 401 or 403 } or
            AppApiException
            {
                ServerCode: ApiErrorCodes.Forbidden or ApiErrorCodes.SessionExpired or
                ApiErrorCodes.SessionRevoked or ApiErrorCodes.Banned or ApiErrorCodes.Kicked
            };
    }

    private void OnOperationFailed(TextChannelCoordinator coordinator, Exception exception)
    {
        ShowActionError(exception, true);
        if (exception is AppApiException { ServerCode: ApiErrorCodes.Kicked })
            Dispatcher.UIThread.Post(() =>
            {
                if (!_lifetimeToken.IsCancellationRequested) KickedFromServer?.Invoke(this);
            });
    }

    private void OnPresenceFailed(TextChannelCoordinator coordinator, Guid channelId, Exception exception)
    {
        _logger.WriteSafeFailure(exception, "TextPresence", instanceId: ContextKey.InstanceId, channelId: channelId);
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetimeToken.IsCancellationRequested || !ReferenceEquals(coordinator, _coordinator) ||
                SelectedSummary?.Id != channelId || !_coordinator.IsChannelReadable(channelId)) return;
            // Background presence must not replace an unresolved message, history or user-action error.
            if (!TextValue.IsEmpty(ErrorText) &&
                _errorOwner?.StartsWith("presence:", StringComparison.Ordinal) != true) return;
            SetActionError(exception, $"presence:{channelId}");
        });
    }

    private void OnPresenceRecovered(TextChannelCoordinator coordinator, Guid channelId)
    {
        _logger.Information("Text presence recovered. InstanceId={InstanceId} ChannelId={ChannelId}",
            ContextKey.InstanceId, channelId);
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetimeToken.IsCancellationRequested || !ReferenceEquals(coordinator, _coordinator) ||
                SelectedSummary?.Id != channelId || !_coordinator.IsChannelReadable(channelId)) return;
            ClearActionError($"presence:{channelId}");
        });
    }

    private void OnNotificationBannersDisabled(TextChannelCoordinator coordinator, Guid channel)
    {
        CancelChannelNotifications(channel);
    }

    private void OnScopeRevoked(TextChannelCoordinator coordinator, Guid channel)
    {
        var temporary = _channelSnapshot?.Any(item => item.Id == channel && item.IsTemporary) == true;
        _readCursor.Invalidate(channel);
        _participantStore.Clear(channel);
        CancelChannelNotifications(channel);
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetimeToken.IsCancellationRequested) return;
            if (SelectedSummary?.Id == channel) UnsavedChanges.CancelFor(this);
            ForgetChannelReply(channel);
            InvalidateVoiceScope(channel);
            NavigationMessenger.Send(new AutoModSourceAccessInvalidated(MessageSource));
            InvalidateForumAccess(channel);
            if (_pollDrafts.Remove(channel, out var poll) && poll is not null && ReferenceEquals(PollDraft, poll.Draft))
            {
                IsPollComposerOpen = false;
                PollDraft = null;
            }
            if (_activePollChannel == channel)
            {
                IsPollComposerOpen = false;
                PollDraft = null;
                _activePollState = null;
                _activePollChannel = null;
            }
            OnPropertyChanged(nameof(PollComposerLabel));
            if (SelectedSummary?.Id == channel) DiscardMessageEdits();
            if (temporary) Composer.ForgetChannel(channel);
            RestartSearch();
            foreach (var row in _attachmentSends.Where(row => row.Submission.ChannelId == channel))
                _ = row.Submission.CancelAsync();
            Downloads.CancelScope(channel);
            if (ManagementSelectedChannelItem?.Summary.Id == channel) InvalidateManagementPermissions();
            ClearBotInteractionPresentation(channel);
            if (SelectedSummary?.Id != channel) return;
            ResetBotCommandScope();
            if (temporary)
            {
                Draft = string.Empty;
                Composer.ForgetChannel(channel);
            }

            _featureScope = null;
            _featureLoads.Cancel();
            ClearPinnedMessages();
            Permissions = ChannelPermission.None;
            RefreshChatActions();
            OnPropertyChanged(nameof(CanCompose));
            SendCommand.NotifyCanExecuteChanged();
            RefreshParticipantView();
            RefreshMessages();
        });
    }

    private void ShowActionError(Exception exception, bool transport = false, string? owner = null,
        Guid? channelId = null)
    {
        _logger.WriteSafeFailure(exception, "TextChannelAction");
        Dispatcher.UIThread.Post(() =>
        {
            if (!(!_lifetime.IsCancellationRequested && (channelId is null ||
                                                       (SelectedSummary?.Id == channelId &&
                                                        _coordinator.IsChannelReadable(channelId.Value))))) return;

            SetActionError(exception);
            _transportError = owner is null && (transport || exception is AppApiException
            {
                Code: AppApiError.Unreachable or AppApiError.Timeout
            });
            _errorOwner = owner;
        });
    }

    private void SetActionError(Exception exception, string? owner = null)
    {
        _transportError = false;
        _errorOwner = owner;
        if (exception is AppApiException
            {
                ServerCode: ApiErrorCodes.AutoModBlocked or ApiErrorCodes.MemberTimedOut or
                ApiErrorCodes.AutoModUnavailable
            })
        {
            _errorKey = null;
            ErrorText = ModerationFeedback.ForException(exception, "UiActionFailed");
            return;
        }

        _errorKey = exception switch
        {
            AppApiException { ServerCode: ApiErrorCodes.Kicked } => "ConnectionError_Kicked",
            AppApiException { ServerCode: ApiErrorCodes.Forbidden } => "ChannelActionForbidden",
            AppApiException { ServerCode: ApiErrorCodes.ForumPostLimitReached } => "ForumActiveLimitReached",
            AppApiException { ServerCode: ApiErrorCodes.PinLimitReached } => "PinsLimitReached",
            AppApiException { ServerCode: ApiErrorCodes.Conflict } => "ChannelActionConflict",
            _ => "UiActionFailed"
        };
        ErrorText = TextValue.Resource(_errorKey);
    }

    private void ClearTransportError()
    {
        if (!_transportError || _coordinator.State != TextConnectionState.Connected ||
            _coordinator.Channels.Any(channel =>
                _coordinator.GetOutgoing(channel.Id).Any(item => item.State == TextOutgoingState.Failed))) return;
        _transportError = false;
        _errorKey = null;
        ErrorText = string.Empty;
    }

    private void ClearActionError(string owner)
    {
        if (_errorOwner != owner) return;
        _errorOwner = null;
        _errorKey = null;
        ErrorText = string.Empty;
    }

    private void LoadNotificationSettings()
    {
        var server = _notificationPreferences?.Resolve(ContextKey, serverAddress: SessionContext.ServerAddress) ??
                     TextNotificationMode.MentionsOnly;
        _coordinator.SetNotificationSettings(null, server);
        var staleLocalMutes = new List<Guid>();
        if (_notificationPreferences is not null)
            foreach (var pair in _notificationPreferences.GetChannelOverrides(ContextKey, SessionContext.ServerAddress))
            {
                _coordinator.SetNotificationSettings(pair.Key, pair.Value);
                if (pair.Value == TextNotificationMode.Nothing) staleLocalMutes.Add(pair.Key);
            }
        _coordinator.RegisterProfileMuteScopes(staleLocalMutes);
    }

    private void OnProfileChannelMuteChanged(TextChannelCoordinator coordinator, Guid channelId, bool isMuted)
    {
        if (!ReferenceEquals(coordinator, _coordinator)) return;
        var mode = _notificationPreferences?.Resolve(ContextKey, channelId, ServerAddress) ??
                   TextNotificationMode.MentionsOnly;
        if (!isMuted && mode == TextNotificationMode.Nothing)
        {
            mode = TextNotificationMode.MentionsOnly;
            try
            {
                _notificationPreferences?.Set(ContextKey, channelId, mode, ServerAddress);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.WriteSafeFailure(exception, "SaveProfileChannelNotificationPreference");
            }
            _coordinator.SetNotificationSettings(channelId, mode);
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetimeToken.IsCancellationRequested || !ReferenceEquals(coordinator, _coordinator)) return;
            if (_notificationSettingsChannel == channelId)
                NotificationSettings?.Synchronize(isMuted ? TextNotificationMode.Nothing : mode);
            RefreshChannelNotificationIndicator(channelId);
            RefreshNotificationUnreadCount();
        });
    }

    private void PersistNotificationSettings(Guid channel, TextNotificationMode mode)
    {
        if (_lifetimeToken.IsCancellationRequested || !_coordinator.IsChannelReadable(channel)) return;
        _coordinator.SetNotificationSettings(channel, mode);
        _notificationSettingsChannel = channel;
        RefreshNotificationUnreadCount();
        try
        {
            _notificationPreferences?.Set(ContextKey, channel, mode, SessionContext.ServerAddress);
            _ = SyncChannelMutePreferenceAsync(channel, mode == TextNotificationMode.Nothing);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowActionError(exception);
        }
        RefreshChannelNotificationIndicator(channel);
    }

    private async Task SyncChannelMutePreferenceAsync(Guid channel, bool isMuted)
    {
        try
        {
            await _coordinator.SetProfileChannelMutedAsync(channel, isMuted, _lifetimeToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "SyncChannelMutePreference");
        }
    }

    private void StartChannelFeatureLoad() =>
        _featureLoads.Start(LoadChannelFeaturesAsync, _lifetimeToken,
            error => _logger.WriteSafeFailure(error, "TextChannelFeatures"));

    private bool IsCurrentFeatureLoad(CancellationTokenSource source, ChannelSummary selected,
        CancellationToken token)
    {
        return !token.IsCancellationRequested && !_lifetime.IsCancellationRequested &&
               _featureLoads.IsCurrent(source) &&
               SelectedSummary is { } current && current.Id == selected.Id && current.Version == selected.Version &&
               (current.Type != ChannelType.Text && !current.IsTemporary ||
                _coordinator.IsChannelReadable(current.Id)) &&
               _coordinator.GetChannelPermissions(current.Id) == selected.Permissions;
    }

    private async Task LoadChannelFeaturesAsync()
    {
        if (_lifetime.IsCancellationRequested) return;
        var selected = SelectedSummary;
        if (selected is null)
        {
            _featureScope = null;
            _featureLoads.Cancel();
            Permissions = _coordinator.ServerPermissions;
            RefreshChatActions();
            Participants.Clear();
            return;
        }

        if ((selected.Type == ChannelType.Text || selected.IsTemporary) && !_coordinator.IsChannelReadable(selected.Id))
        {
            _featureScope = null;
            _featureLoads.Cancel();
            Permissions = ChannelPermission.None;
            RefreshChatActions();
            Participants.Clear();
            return;
        }

        if (_featureScope == selected.Id && _featureVersion == selected.Version &&
            Permissions == selected.Permissions && !FeatureLoadToken.IsCancellationRequested) return;
        _featureScope = selected.Id;
        _featureVersion = selected.Version;
        // SelectedSummary already carries the server's confirmed permissions.
        // Do not revoke and regrant them while renewing requests for this scope.
        Permissions = selected.Permissions;
        RefreshChatActions();
        var source = _featureLoads.Begin(_lifetimeToken);
        var cancellationToken = source.Token;
        try
        {
            if (!IsCurrentFeatureLoad(source, selected, cancellationToken)) return;
            if (_pinRefresh.IsDirty && _coordinator.IsChannelReadable(selected.Id)) OnPinsChanged(_coordinator, selected.Id);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!IsCurrentFeatureLoad(source, selected, cancellationToken)) return;
                Permissions = selected.Permissions;
                ClearActionError($"features:{selected.Id}");
                RefreshMessages();
            }, DispatcherPriority.Default, cancellationToken);
            if (!IsCurrentFeatureLoad(source, selected, cancellationToken)) return;
            await RefreshParticipantsAsync(selected, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            if (!IsCurrentFeatureLoad(source, selected, cancellationToken)) return;
            _logger.WriteSafeFailure(exception, "TextChannelAction");
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsCurrentFeatureLoad(source, selected, cancellationToken)) return;
                _featureScope = null;
                SetActionError(exception, $"features:{selected.Id}");
            });
        }
        finally
        {
            _featureLoads.Release(source);
        }
    }

    private async Task RefreshParticipantsAsync(ChannelSummary? requestedChannel = null,
        CancellationToken? selectionToken = null)
    {
        var selected = requestedChannel ?? SelectedSummary;
        if (selected is not { CanRead: true } ||
            (selected.Type != ChannelType.Text && !selected.IsTemporary) ||
            !_coordinator.IsChannelReadable(selected.Id)) return;
        // Cache before I/O: selection loads can outlive disposal of the lifetime source.
        var lifetimeToken = _lifetime.Token;
        var generation = _participantStore.GetGeneration(selected.Id);
        var accessToken = _featureAccessToken;
        using var source = selectionToken.HasValue || FeatureLoadToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken, selectionToken ?? FeatureLoadToken)
            : CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        try
        {
            var snapshot = await _managementApi
                .GetParticipantsAsync(SessionContext.ServerAddress, accessToken, selected.Id, source.Token)
                .ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (source.IsCancellationRequested || accessToken != _featureAccessToken ||
                    SelectedSummary?.Id != selected.Id || snapshot.ChannelId != selected.Id ||
                    !_coordinator.IsChannelReadable(selected.Id) ||
                    !_participantStore.TryReplace(snapshot, _coordinator.ServerUtcNow, generation)) return;
                RefreshParticipantView();
            }, DispatcherPriority.Default, lifetimeToken);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (source.IsCancellationRequested || accessToken != _featureAccessToken ||
                    SelectedSummary?.Id != selected.Id ||
                    _participantStore.GetGeneration(selected.Id) != generation) return;
                if (!IsAccessDenied(exception)) return;

                _participantStore.Clear(selected.Id);
                RefreshParticipantView();
            }, DispatcherPriority.Default, lifetimeToken);
            _logger.WriteSafeFailure(exception, "TextParticipantPresence", LogEventLevel.Debug);
        }
    }

    private void RefreshParticipantView()
    {
        if (SelectedSummary is not { CanRead: true } selected || !_coordinator.IsChannelReadable(selected.Id))
        {
            Participants.Clear();
            _participantsExpireAt = null;
            return;
        }

        var desired = _participantStore.Get(selected.Id, _coordinator.ServerUtcNow);
        _participantsExpireAt = desired.Count == 0 ? null : desired.Min(item => item.ExpiresAt);
        ChannelParticipantPresentation.Reconcile(Participants, desired);
        if (_viewActive) SignalTransientRefresh();
    }

    private void OnChannelParticipantChanged(ChannelParticipantChanged notice)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetimeToken.IsCancellationRequested || !_coordinator.IsChannelReadable(notice.ChannelId)) return;
            _participantStore.Apply(notice);
            if (SelectedSummary?.Id == notice.ChannelId) RefreshParticipantView();
        });
    }
}
