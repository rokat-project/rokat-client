using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Application.DirectMessages;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Services.Profiles;
using Rokat.Desktop.ViewModels.Chat;
using Rokat.GameActivity.Catalog;
using Rokat.Platform.Windows.GameActivity;
using Serilog;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Owns one cancellable server-authorized card and releases its media when the popup closes or context changes.</summary>
internal sealed class ProfileCardSession(
    IProfileApi api,
    ManualGameMappings gameMappings,
    ILogger logger,
    Func<ServerContextEntry?> currentContext,
    Func<ServerContextKey, Guid, AvatarImageItem> getAvatar,
    CancellationToken lifetime)
{
    public Profile.ProfileCardViewModel Card { get; } = new();
    private CancellationTokenSource? _cardLoad;
    private CancellationToken _cardToken;
    private long _cardRevision;
    private long _cardGameRevision;
    private Guid? _requestedCardUserId;
    private GameActivityChanged? _pendingCardGame;
    private bool _pendingCardRefresh;
    private MemberCardDto? _openCardData;
    private DirectConversationKey? _cardConversation;
    private ProfileAvatarContent? _cardAvatar, _cardBanner;
    private (ServerContext Context, string Token)? _mediaCredentials;
    private CancellationTokenSource? _cardAvatarLoad, _cardBannerLoad;
    public bool IsOpen { get; private set; }
    private DirectMessagesViewModel? _messages;
    public ServerContextEntry? Context { get; private set; }
    public Guid? UserId => _openCardData?.UserId;
    public bool HasConversation => _cardConversation.HasValue;
    public event Action? VisibilityChanged;
    public event Action? EditRequested;

    public async Task<bool> OpenAsync(ServerContextEntry? context, Guid userId,
        Profile.PresenceSelectorViewModel presence, DirectConversationKey? conversation = null,
        DirectMessagesViewModel? messages = null)
    {
        if (userId == Guid.Empty || context is not { IsConnected: true } ||
            context.Context.SessionToken is not { } accessToken) return false;
        var session = context.Context;
        Close();
        var owner = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        var token = owner.Token;
        _cardLoad = owner;
        _cardToken = token;
        Context = context;
        _cardConversation = conversation;
        _messages = messages;
        if (messages is not null)
            messages.PropertyChanged += OnCardConversationChanged;
        _requestedCardUserId = userId;
        try
        {
            var data = await api.GetMemberCardAsync(context.ServerAddress, accessToken, userId, token)
                .ConfigureAwait(true);
            if (!ReferenceEquals(_cardLoad, owner) || !IsCurrentSession(session, accessToken) ||
                token.IsCancellationRequested) return false;
            if (_pendingCardGame is { } gameNotice) data = data with { GameActivity = gameNotice.Activity };
            _openCardData = data;
            IsOpen = true;
            Card.PresenceSelector = userId == context.Context.UserId ? presence : null;
            ApplyCard();
            Card.SetMediaLoading(true);
            Card.EditCommand = userId == context.Context.UserId
                ? new RelayCommand(() =>
                {
                    Close();
                    EditRequested?.Invoke();
                })
                : null;
            VisibilityChanged?.Invoke();
            _ = LoadCardMediaAsync(session, accessToken, data, owner, token);
            RefreshOpenCardGame();
            if (!_pendingCardRefresh) return true;

            _pendingCardRefresh = false;
            Refresh(userId);

            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            logger.WriteSafeFailure(exception, "ProfileCardLoad");
            return false;
        }
        finally
        {
            if (!IsOpen && ReferenceEquals(_cardLoad, owner)) Close();
        }
    }

    public void ObserveContext(ServerContextEntry entry)
    {
        if (!ReferenceEquals(entry, Context)) return;
        if (!IsCurrent(entry) || entry.Context.SessionToken is not { } accessToken)
        {
            Close();
            return;
        }

        if (_mediaCredentials is not { } previous || previous == (entry.Context, accessToken) ||
            _openCardData is not { } data || _cardLoad is not { } owner) return;
        if (previous.Context.UserId != entry.UserId || previous.Context.InstanceId != entry.InstanceId ||
            previous.Context.ServerAddress != entry.ServerAddress)
        {
            Close();
            return;
        }

        // Ready images survive credential rotation. Pending requests must use the new session.
        CancelCardMediaLoad(false);
        CancelCardMediaLoad(true);
        _ = LoadCardMediaAsync(entry.Context, accessToken, data, owner, _cardToken);
    }

    private bool IsCurrent(ServerContextEntry context) =>
        context.IsConnected && (_cardConversation is { } key
            ? context.InstanceId == key.InstanceId && context.UserId == key.ProfileId &&
              !context.SetupRequired && _messages?.IsViewingConversation(key) == true
            : ReferenceEquals(context, currentContext()));

    private bool IsCurrentSession(ServerContext session, string accessToken) =>
        Context is { } entry && ReferenceEquals(entry.Context, session) &&
        session.SessionToken == accessToken && IsCurrent(entry);

    public bool MatchesChat(TextChatViewModel chat) =>
        Context is { } context && context.InstanceId == chat.ContextKey.InstanceId &&
        context.UserId == chat.UserId && context.ServerAddress == chat.ServerAddress;

    private void OnCardConversationChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(DirectMessagesViewModel.Selected) or
            nameof(DirectMessagesViewModel.ShowConversation) or nameof(DirectMessagesViewModel.ShowConversationPane))) return;
        if (_cardConversation is { } key && _messages?.IsViewingConversation(key) != true)
            Close();
    }

    private Task LoadCardMediaAsync(ServerContext context, string accessToken, MemberCardDto data,
        CancellationTokenSource owner, CancellationToken token)
    {
        _mediaCredentials = (context, accessToken);
        var avatar = LoadCardMediumAsync(context, accessToken, data, owner, false, token);
        var banner = LoadCardMediumAsync(context, accessToken, data, owner, true, token);
        UpdateCardMediaLoading();
        return Task.WhenAll(avatar, banner);
    }

    private async Task LoadCardMediumAsync(ServerContext context, string accessToken, MemberCardDto data,
        CancellationTokenSource owner, bool banner, CancellationToken token)
    {
        if (banner
                ? data.BannerUrl is null || _cardBanner is not null || _cardBannerLoad is not null
                : data.AvatarUrl is null || _cardAvatar is not null || _cardAvatarLoad is not null) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (banner) _cardBannerLoad = request;
        else _cardAvatarLoad = request;
        UpdateCardMediaLoading();
        try
        {
            var content = await (banner
                ? api.GetBannerAsync(context.ServerAddress, accessToken, data.UserId, data.BannerVersion,
                    request.Token)
                : api.GetAvatarAsync(context.ServerAddress, accessToken, data.UserId, data.AvatarVersion,
                    request.Token)).ConfigureAwait(true);
            if (!ReferenceEquals(_cardLoad, owner) || request.IsCancellationRequested || !IsOpen ||
                !IsCurrentSession(context, accessToken) ||
                !ReferenceEquals(banner ? _cardBannerLoad : _cardAvatarLoad, request)) return;
            if (banner) _cardBanner = content;
            else _cardAvatar = content;
            Card.SetMedia(_cardAvatar, _cardBanner);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.WriteSafeFailure(exception, "ProfileCardMedia");
        }
        finally
        {
            switch (banner)
            {
                case true when ReferenceEquals(_cardBannerLoad, request):
                    _cardBannerLoad = null;
                    break;
                case false when ReferenceEquals(_cardAvatarLoad, request):
                    _cardAvatarLoad = null;
                    break;
            }
            if (ReferenceEquals(_cardLoad, owner)) UpdateCardMediaLoading();
        }
    }

    private void UpdateCardMediaLoading()
    {
        Card.SetMediaLoading(_cardAvatarLoad is not null, _cardBannerLoad is not null);
    }

    private void CancelCardMediaLoad(bool banner)
    {
        var request = banner ? _cardBannerLoad : _cardAvatarLoad;
        if (banner) _cardBannerLoad = null;
        else _cardAvatarLoad = null;
        request?.Cancel();
    }

    private void RefreshOpenCardGame()
    {
        if (!IsOpen || _openCardData is not { } data || _cardLoad is not { } owner) return;
        var revision = ++_cardGameRevision;
        Card.LaunchGameCommand = null;
        _ = LoadCardGameAsync(data, owner, revision, _cardToken);
    }

    private async Task LoadCardGameAsync(MemberCardDto data, CancellationTokenSource owner, long revision, CancellationToken token)
    {
        try
        {
            if (token.IsCancellationRequested || !ReferenceEquals(_cardLoad, owner) || !IsOpen ||
                revision != _cardGameRevision) return;
            await ConfigureGameLaunchAsync(data, revision, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.WriteSafeFailure(exception, "ProfileCardGame");
        }
    }

    public void ApplyGameNotice(GameActivityChanged notice)
    {
        if (!IsOpen && _requestedCardUserId == notice.UserId)
        {
            _pendingCardGame = notice;
            return;
        }

        if (!IsOpen || _openCardData?.UserId != notice.UserId) return;
        _cardRevision++;
        _openCardData = _openCardData with { GameActivity = notice.Activity };
        ApplyCard();
        RefreshOpenCardGame();
    }

    private async Task ConfigureGameLaunchAsync(MemberCardDto card, long revision, CancellationToken token)
    {
        Card.LaunchGameCommand = null;
        if (card.GameActivity is not { } game) return;
        var entry = gameMappings.FindById(game.GameId) ??
                    gameMappings.Entries.FirstOrDefault(item => item.Id == game.GameId);
        if (entry is null) return;
        var uri = await WindowsGameLaunchResolver.ResolveLaunchUriAsync(entry, token).ConfigureAwait(true);
        if (uri is null || _openCardData?.GameActivity?.GameId != game.GameId || token.IsCancellationRequested ||
            revision != _cardGameRevision) return;
        Card.LaunchGameCommand = new RelayCommand(() =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
            }
            catch (Exception exception)
            {
                logger.WriteSafeFailure(exception, "GameLaunch");
            }
        });
    }

    public void ApplyPresence(ServerContextEntry entry, PresenceStatus presence, PresenceStatus status)
    {
        if (!ReferenceEquals(Context, entry) || _openCardData is not { } card ||
            card.UserId != entry.Context.UserId) return;

        _openCardData = card with
        {
            Presence = presence,
            IsOnline = presence != PresenceStatus.Invisible,
            GameActivity = status == PresenceStatus.Invisible ? null : card.GameActivity
        };
        ApplyCard();
    }

    private void ApplyCard()
    {
        if (_openCardData is not { } data || Context is not { } context) return;
        Card.Apply(data, getAvatar(context.Key, data.UserId),
            avatarContent: _cardAvatar,
            bannerContent: _cardBanner);
    }

    public void Close()
    {
        if (_messages is { } messages)
            messages.PropertyChanged -= OnCardConversationChanged;
        _messages = null;
        _cardConversation = null;
        Card.SetMediaLoading(false);
        _cardRevision++;
        _cardGameRevision++;
        _cardLoad?.Cancel();
        CancelCardMediaLoad(false);
        CancelCardMediaLoad(true);
        _cardLoad?.Dispose();
        _cardLoad = null;
        _cardToken = CancellationToken.None;
        _requestedCardUserId = null;
        _pendingCardGame = null;
        _pendingCardRefresh = false;
        _openCardData = null;
        Context = null;
        _mediaCredentials = null;
        IsOpen = false;
        _cardAvatar = _cardBanner = null;
        Card.SetVisible(false);
        Card.SetMedia(null, null);
        Card.PresenceSelector = null;
        Card.LaunchGameCommand = null;
        VisibilityChanged?.Invoke();
    }

    public void Refresh(Guid userId)
    {
        if (!IsOpen)
        {
            if (_requestedCardUserId == userId) _pendingCardRefresh = true;
            return;
        }

        if (_openCardData?.UserId == userId) _ = RefreshAsync(userId);
    }

    public async Task RefreshAsync(Guid userId)
    {
        if (Context is not { } context || !IsCurrent(context) ||
            context.Context.SessionToken is not { } accessToken || _cardLoad is not { } owner) return;
        var session = context.Context;
        var revision = ++_cardRevision;
        var token = _cardToken;
        try
        {
            var data = await api.GetMemberCardAsync(context.ServerAddress, accessToken, userId, token)
                .ConfigureAwait(true);
            if (!IsOpen || !ReferenceEquals(_cardLoad, owner) || token.IsCancellationRequested ||
                revision != _cardRevision || _openCardData?.UserId != userId || !IsCurrentSession(session, accessToken)) return;
            var avatarChanged = data.AvatarVersion != _openCardData.AvatarVersion ||
                                data.AvatarUrl != _openCardData.AvatarUrl;
            var bannerChanged = data.BannerVersion != _openCardData.BannerVersion ||
                                data.BannerUrl != _openCardData.BannerUrl;
            var gameChanged = data.GameActivity != _openCardData.GameActivity;
            _openCardData = data;
            if (avatarChanged)
            {
                CancelCardMediaLoad(false);
                _cardAvatar = null;
            }

            if (bannerChanged)
            {
                CancelCardMediaLoad(true);
                _cardBanner = null;
            }

            ApplyCard();
            if (avatarChanged || bannerChanged)
                _ = LoadCardMediaAsync(session, accessToken, data, owner, token);

            UpdateCardMediaLoading();

            if (gameChanged) RefreshOpenCardGame();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (AppApiException exception) when (exception.StatusCode == 404)
        {
            if (IsOpen && ReferenceEquals(_cardLoad, owner) && revision == _cardRevision &&
                IsCurrentSession(session, accessToken))
                Close();
        }
        catch (Exception exception)
        {
            logger.WriteSafeFailure(exception, "ProfileCardRefresh");
        }
    }
}
