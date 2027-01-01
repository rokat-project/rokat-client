using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.ViewModels.Chat;
using Serilog.Events;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Owns presence and chat for each connected server.</summary>
public sealed partial class MainWindowViewModel
{
    private ServerContext? CurrentChatContext(TextChatViewModel chat) =>
        ReferenceEquals(_chats.GetValueOrDefault(chat.ContextKey), chat) ? chat.SessionContext : null;

    private TextChatViewModel? ChatFor(ServerContext context)
    {
        var key = new TextContextKey(context.InstanceId, context.UserId);
        return _chats.TryGetValue(key, out var chat) && ReferenceEquals(chat.SessionContext, context) ? chat : null;
    }

    private async Task StopChatAsync(ServerContext context)
    {
        var key = new TextContextKey(context.InstanceId, context.UserId);
        if (!_chats.TryGetValue(key, out var chat)) return;
        // A cancelled replacement can still own the previous transport at this address.
        if (!ReferenceEquals(chat.SessionContext, context) &&
            (chat.ServerAddress != context.ServerAddress || IsCurrentChatContext(chat.SessionContext))) return;
        // The key must be reusable immediately, but exit still owns the pending profile writes.
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _closingChats.Add(closed.Task);
        try
        {
            _chats.Remove(key);
            DirectMessages?.SetAvatarDirectory(key, null);
            DetachChatHandlers(chat);
            if (ReferenceEquals(Chat, chat)) Chat = null;
            await chat.DisposeAsync().ConfigureAwait(true);
            RefreshShellState();
        }
        finally
        {
            _closingChats.Remove(closed.Task);
            closed.SetResult();
        }
    }

    private void DetachChatHandlers(TextChatViewModel chat)
    {
        chat.PropertyChanged -= OnShellChatChanged;
        chat.ProfileChanged -= OnChatProfileChanged;
        chat.KickedFromServer -= OnChatKickedFromServer;
        chat.SessionRejected -= OnChatSessionRejected;
        chat.GameActivityChanged -= OnChatGameActivityChanged;
        chat.ServerInfoChanged -= OnChatServerInfoChanged;
        chat.QuickNotificationReceived -= OnChatQuickNotificationReceived;
        chat.MemberModerationNoticeReceived -= OnChatMemberModerationNoticeReceived;
        chat.BotProposalSnapshotChanged -= OnBotProposalSnapshotChanged;
        chat.BotProposalReceived -= OnBotProposalReceived;
    }

    private Task StopContextSessionAsync(ServerContext context)
    {
        var key = new ServerContextKey(context.InstanceId, context.ServerAddress);
        if (_serverSessions is not null) return _serverSessions.StopAsync(key);
        RetireProfileSession(key);
        return Task.CompletedTask;
    }

    private Task StartContextSessionAsync(ServerContext context) =>
        _serverSessions?.StartAsync(context) ?? Task.CompletedTask;

    private async Task RunConnectedSessionAsync(ServerContext context, CancellationToken token)
    {
        _ = AttachDirectMessagesAsync(context);
        await _presenceCoordinator.RunAsync(() => context, token, exception =>
        {
            _logger.WriteSafeFailure(exception, "ServerPresenceHeartbeat", LogEventLevel.Debug);
            if (exception is AppApiException { ServerCode: { } reason } &&
                ConnectionCoordinator.RequiresExplicitSignIn(reason))
                Dispatcher.UIThread.Post(() => _ = RejectSessionAsync(context, reason));
        }, IsPresenceActive, OnPresenceReceived, () => Volatile.Read(ref _presenceRevision)).ConfigureAwait(true);
    }

    private readonly HashSet<ServerContext> _retryingChatBindings = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<ServerContext> _failedChatStarts = new(ReferenceEqualityComparer.Instance);

    public bool HasChatStartError => !HasChat && ActiveContext is { IsConnected: true, SetupRequired: false } entry &&
                                     _failedChatStarts.Contains(entry.Context) && !IsChatStartRetrying;

    public bool IsChatStartRetrying => !HasChat && ActiveContext is { IsConnected: true } entry &&
                                       _retryingChatBindings.Contains(entry.Context);

    private void RefreshChatStartStatus()
    {
        OnPropertyChanged(nameof(HasChatStartError));
        OnPropertyChanged(nameof(IsChatStartRetrying));
    }

    [RelayCommand]
    private async Task RetryChatStartAsync()
    {
        if (!HasChatStartError || ActiveContext is not { } entry || _lifetime.IsCancellationRequested) return;
        try
        {
            await StartChatAsync(entry.Context).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    private async Task RetryChatBindingAsync(ServerContext context, TimeSpan? retryAfter)
    {
        if (!_retryingChatBindings.Add(context)) return;
        RefreshChatStartStatus();
        try
        {
            var token = _lifetime.Token;
            var delay = TimeSpan.FromSeconds(1);
            while (IsCurrentChatContext(context))
            {
                await Task.Delay(ApiRetryDelay.WithJitter(delay, retryAfter), token).ConfigureAwait(true);
                if (!IsCurrentChatContext(context) || ChatFor(context) is not null) return;
                try
                {
                    await StartChatOnceAsync(context, true, token).ConfigureAwait(true);
                    return;
                }
                catch (Exception error) when (!token.IsCancellationRequested &&
                                              TextChannelCoordinator.CanRetryConnection(error))
                {
                    retryAfter = (error as AppApiException)?.RetryAfter;
                    delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 10));
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            _logger.WriteSafeFailure(error, "TextContextReconnect");
        }
        finally
        {
            _retryingChatBindings.Remove(context);
            RefreshChatStartStatus();
        }
    }

    private async Task StartChatAsync(ServerContext context, bool activate = true,
        CancellationToken? sessionToken = null)
    {
        var cancellationToken = sessionToken ?? _lifetime.Token;
        try
        {
            await StartChatOnceAsync(context, activate, cancellationToken).ConfigureAwait(true);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
                                      TextChannelCoordinator.CanRetryConnection(error))
        {
            // Release the server selection and chat start gates during the retry delay.
            _logger.WriteSafeFailure(error, "TextContextReconnect");
            _ = RetryChatBindingAsync(context, (error as AppApiException)?.RetryAfter);
        }
    }

    private async Task StartChatOnceAsync(ServerContext context, bool activate, CancellationToken cancellationToken)
    {
        if (context.SessionToken is null || context.SetupRequired) return;
        var key = new TextContextKey(context.InstanceId, context.UserId);
        using var start = await _chatStarts.EnterAsync(key, cancellationToken).ConfigureAwait(true);
        try
        {
            await StartChatCoreAsync(context, key, activate, cancellationToken).ConfigureAwait(true);
            if (ChatFor(context) is not null && _failedChatStarts.Remove(context)) RefreshChatStartStatus();
        }
        catch (AppApiException error) when (error.ServerCode is { } reason &&
                                            ConnectionCoordinator.RequiresExplicitSignIn(reason))
        {
            Dispatcher.UIThread.Post(() => _ = RejectSessionAsync(context, reason));
        }
        catch (Exception error) when (error is not OperationCanceledException &&
                                      !TextChannelCoordinator.CanRetryConnection(error))
        {
            // A new chat and a retained chat rebinding to a refreshed session can both fail here.
            _logger.WriteSafeFailure(error, "TextContextStartup");
            if (!cancellationToken.IsCancellationRequested && IsCurrentChatContext(context) &&
                ChatFor(context) is null && _failedChatStarts.Add(context))
                RefreshChatStartStatus();
        }
    }

    private bool IsCurrentChatContext(ServerContext context)
    {
        return _contextManager is null
               || Contexts.Any(entry =>
                   ReferenceEquals(entry.Context, context) &&
                   entry is { IsEnabled: true, IsConnected: true });
    }

    private async Task StartChatCoreAsync(ServerContext context, TextContextKey key, bool activate,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsCurrentChatContext(context) || context.SessionToken is null) return;
        // The channel readers capture their server address at construction.
        if (_chats.TryGetValue(key, out var prior) && prior.ServerAddress != context.ServerAddress)
        {
            await StopChatAsync(prior.SessionContext).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentChatContext(context) || context.SessionToken is null) return;
        }
        if (_chats.TryGetValue(key, out var existing))
        {
            EnsureProfileSession(context);
            if (!ReferenceEquals(existing.SessionContext, context))
            {
                await existing.ReconnectSessionAsync(context, cancellationToken).ConfigureAwait(true);
                if (ChatFor(context) != existing) return;
                if (!IsCurrentChatContext(context))
                {
                    await StopChatAsync(context).ConfigureAwait(true);
                    return;
                }
            }

            if (!activate || !ReferenceEquals(ActiveContext?.Context, context)) return;

            Chat = existing;
            RefreshNotificationRouting();
            return;
        }

        TextChatViewModel? candidate = null;
        try
        {
            var chat = candidate = new TextChatViewModel(context, _apis, _realtimeFactory, _logger,
                _notificationService, _notificationPreferences, _notificationSound, _navigationPreferences,
                navigationMessenger: _chatNavigationMessenger)
            { UnsavedChanges = UnsavedChanges };
            chat.ServerEmojis.ConfigureRecents(ShellPreferences.RecentServerEmojiIds.GetValueOrDefault(context.InstanceId),
                ids =>
                {
                    ShellPreferences.RecentServerEmojiIds[context.InstanceId] = ids;
                    ShellPreferences.ScheduleSave();
                });
            chat.SetVoiceMessageRoom(Voice);
            chat.SetDoNotDisturb(IsDoNotDisturb(key));
            chat.SetProfileSession(EnsureProfileSession(context));
            chat.ProfileChanged += OnChatProfileChanged;
            chat.KickedFromServer += OnChatKickedFromServer;
            chat.SessionRejected += OnChatSessionRejected;
            chat.GameActivityChanged += OnChatGameActivityChanged;
            chat.ServerInfoChanged += OnChatServerInfoChanged;
            chat.QuickNotificationReceived += OnChatQuickNotificationReceived;
            chat.MemberModerationNoticeReceived += OnChatMemberModerationNoticeReceived;
            chat.PropertyChanged += OnShellChatChanged;
            var initialGame = CurrentPublishedGame(key);
            await chat.SetGameActivityAsync(initialGame, cancellationToken).ConfigureAwait(true);
            await chat.StartAsync(cancellationToken).ConfigureAwait(true);
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrentChatContext(context)) return;
            _chats.Add(key, chat);
            candidate = null;
            DirectMessages?.SetAvatarDirectory(key, chat.MemberDirectory);
            chat.SetDoNotDisturb(IsDoNotDisturb(key));
            ApplyDirectAlertPolicy(chat);
            if (initialGame != CurrentPublishedGame(key)) _ = PublishGameAsync(chat);
            RefreshShellState();
            chat.BotProposalSnapshotChanged += OnBotProposalSnapshotChanged;
            chat.BotProposalReceived += OnBotProposalReceived;
            chat.StartBotProposalMonitoring();
            if (activate && ReferenceEquals(ActiveContext?.Context, context))
            {
                Chat = chat;
                RefreshNotificationRouting();
            }
        }
        finally
        {
            if (candidate is not null)
            {
                DetachChatHandlers(candidate);
                await candidate.DisposeAsync().ConfigureAwait(true);
            }
        }
    }

    private void RegisterChatRequests()
    {
        if (_notificationService is not null) _notificationService.Activated += OnChatNotificationActivated;
        _chatNavigationMessenger.Register<MainWindowViewModel, ChatActivationRequested>(this,
            static (shell, request) => shell.OnChatActivationRequested(request));
        RegisterAutoModMessages();
    }

    private void OnChatNotificationActivated(TextNotificationActivation activation)
    {
        if (activation.IsDirectMessage) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_lifetime.IsCancellationRequested || !_chats.TryGetValue(activation.Context, out var chat) ||
                !IsCurrentChatContext(chat.SessionContext)) return;

            chat.ActivateNotification(activation);
        });
    }

    private TextChatViewModel? ResolveChatRequest(ChatMessageSource source)
    {
        return !_lifetime.IsCancellationRequested && _chats.TryGetValue(source.Context, out var chat) &&
               chat.NavigationToken == source.NavigationToken
            ? chat
            : null;
    }

    private void OnChatActivationRequested(ChatActivationRequested request)
        => UiEvent.Observe(ActivateChatAsync(request));

    private async Task ActivateChatAsync(ChatActivationRequested request)
    {
        if (ResolveChatRequest(request.Source) is not { } chat) return;
        var entry = Contexts.FirstOrDefault(item => item is { IsEnabled: true, Context.Session: not null, IsConnected: true } &&
                                                    item.InstanceId == request.Source.Context.InstanceId &&
                                                    item.UserId == request.Source.Context.ProfileId &&
                                                    item.ServerAddress == chat.ServerAddress);
        if (entry is null) return;
        // Assign the order before either server can answer a forum notification lookup.
        var origin = ActiveContext;
        var generation = BeginContentLinkNavigation();
        using var navigation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _contentLinkNavigationCancellation = navigation;
        bool Current() => !navigation.IsCancellationRequested && generation == _contentLinkNavigationGeneration &&
            ReferenceEquals(ActiveContext, origin) && ReferenceEquals(ResolveChatRequest(request.Source), chat) &&
            ReferenceEquals(ChatFor(entry.Context), chat) && entry.IsConnected && Contexts.Contains(entry);
        try
        {
            if (!await TryNavigateChatAsync(confirm => chat.ActivateChannelAsync(request.ChannelId, Current,
                    confirm, navigation.Token), Current, navigation, fromNotification: true)) return;
            SelectContext(entry);
            SelectedVoiceRoom = null;
            IsNewsOpen = false;
        }
        catch (OperationCanceledException) when (navigation.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_contentLinkNavigationCancellation, navigation))
                _contentLinkNavigationCancellation = null;
        }
    }

    private void OnChatSessionRejected(TextChatViewModel chat, string reason)
    {
        if (CurrentChatContext(chat) is { } context)
            _ = RejectSessionAsync(context, reason);
    }

    private async Task RejectSessionAsync(ServerContext context, string reason)
    {
        var entry = Contexts.FirstOrDefault(item => ReferenceEquals(item.Context, context));
        if (entry is null || _contextManager is null || _lifetime.IsCancellationRequested) return;

        try
        {
            await _contextManager.RejectSessionAsync(entry, context, reason, _lifetime.Token).ConfigureAwait(true);
            if (!ReferenceEquals(entry.Context, context) || context.SessionToken is not null) return;
            _directMessageService?.Detach(context);
            var stopSession = StopContextSessionAsync(context);
            var stopChat = StopChatAsync(context);
            var stopVoice = Voice?.DisconnectContextAsync(entry) ?? Task.CompletedTask;
            await Task.WhenAll(stopSession, stopChat, stopVoice).ConfigureAwait(true);
            if (ReferenceEquals(entry, ActiveContext)) SelectContext(entry, explicitSelection: false);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "SessionRejected");
        }
    }
}
