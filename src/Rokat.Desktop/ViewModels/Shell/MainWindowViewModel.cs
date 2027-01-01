using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Client.Core.Audio;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Diagnostics;
using Rokat.Client.Core.News;
using Rokat.Client.Core.Text;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Profile;
using Rokat.Desktop.Services.Profiles;
using Rokat.Desktop.SingleInstance;
using Serilog;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Coordinates desktop link activation, password prompting and server status presentation.</summary>
public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly ServerDiagnostics _diagnostics;
    private readonly ConnectionCoordinator? _connections;
    private readonly ServerContextManager? _contextManager;
    private readonly ConnectionLinkActivation _activation;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _connectionOperationGate = new(1, 1);
    private bool _restoringSavedContexts;
    private readonly ServerApiDependencies _apis;
    private readonly ServerPresenceCoordinator _presenceCoordinator;
    private readonly Func<ITextRealtimeClient> _realtimeFactory;
    private readonly INotificationService? _notificationService;
    private readonly TextNotificationPreferences? _notificationPreferences;
    private readonly IEventSoundPlayer? _notificationSound;
    private readonly IMessenger _shellMessenger;
    private readonly WeakReferenceMessenger _chatNavigationMessenger = new();
    private readonly Dictionary<TextContextKey, Chat.TextChatViewModel> _chats = new();
    private readonly HashSet<Task> _closingChats = [];
    private readonly KeyedOperationGate<TextContextKey> _chatStarts = new();
    private readonly ServerSessionRegistry? _serverSessions;
    private ConnectionLink? _pendingLink;
    private DesktopConnectionState? _activeState;
    private string? _visibleConnectionErrorKey;
    private Func<Task<string?>>? _clipboardTextProvider;
    private Func<TextValue>? _connectionStatusFormatter;
    private bool _backgroundServicesStarted;
    internal CancellationToken ShellLifetime => _lifetime.Token;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DisableContextCommand), nameof(RemoveContextCommand))]
    [NotifyCanExecuteChangedFor(nameof(ReconnectContextCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisconnectServerItemCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteServerProfileCommand))]
    [NotifyCanExecuteChangedFor(nameof(ContinueServerConnectionCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowConnectionPlaceholder), nameof(ShowWorkspaceIllustration),
        nameof(ShowConnectionCancelInHeader), nameof(ShowWelcomeWorkspace), nameof(ShowNewsWorkspace),
        nameof(ServerPanelFeedback))]
    [NotifyCanExecuteChangedFor(nameof(CancelServerConnectionCommand))]
    public partial bool IsServerConnecting { get; private set; }

    public bool ShowConnectionPlaceholder => IsServerConnecting && !HasChat;
    // Keep the shared illustration visible while welcome and connection notifications arrive separately.
    public bool ShowWorkspaceIllustration => ShowConnectionPlaceholder || ShowWelcomeWorkspace;
    public bool ShowConnectionCancelInHeader => IsServerConnecting && HasChat;
    [ObservableProperty] public partial string ConnectionLinkText { get; set; } = string.Empty;
    [ObservableProperty] public partial string Nickname { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ContinueServerConnectionCommand))]
    [NotifyPropertyChangedFor(nameof(ShowPendingServerConnection))]
    public partial bool ShowPasswordPrompt { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServerPanelFeedback))]
    public partial TextValue ConnectionStatusText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChat), nameof(ShowConnectionPlaceholder), nameof(ShowWorkspaceIllustration),
        nameof(ShowConnectionCancelInHeader), nameof(ShowWelcomeWorkspace), nameof(ShowNewsWorkspace))]
    public partial Chat.TextChatViewModel? Chat { get; set; }

    public Voice.VoiceViewModel? Voice { get; private set; }
    public bool HasVoiceControls => Voice is not null;

    public void SetVoice(Voice.VoiceViewModel voice)
    {
        if (Voice is not null)
        {
            Voice.PropertyChanged -= OnShellVoiceChanged;
            Voice.Channels.CollectionChanged -= OnVoiceNavigationChannelsChanged;
        }

        Voice = voice;
        _gameOverlay?.SetVoice(voice);
        foreach (var chat in _chats.Values) chat.SetVoiceMessageRoom(voice);
        Voice.PropertyChanged += OnShellVoiceChanged;
        Voice.Channels.CollectionChanged += OnVoiceNavigationChannelsChanged;
        Voice.SelectContext(ActiveContext);
        Voice.SetProfileSession(CurrentProfile);
        RefreshVoiceNavigationFallback();
        RefreshChannelNavigation();
        OnPropertyChanged(nameof(Voice));
        OnPropertyChanged(nameof(HasVoiceControls));
        RefreshShellState();
    }

    public MainWindowViewModel(ServerDiagnostics diagnostics, ConnectionCoordinator? connections,
        IConnectionLinkService linkService, ILogger logger, ServerApiDependencies apis,
        Func<ITextRealtimeClient> realtimeFactory, ServerContextManager? contextManager = null,
        INotificationService? notificationService = null, TextNotificationPreferences? notificationPreferences = null,
        IEventSoundPlayer? notificationSound = null,
        ProfileEditorSnapshot? localProfileSnapshot = null, IMessenger? shellMessenger = null,
        NewsFeedClient? newsFeed = null, PasswordCredentialStore? profileCredentialStore = null)
    {
        _localProfile = localProfileSnapshot is null
            ? DesktopLocalProfile.Load()
            : DesktopLocalProfile.FromSnapshot(localProfileSnapshot);
        _disableProfileAnimations = _localProfile.DisableProfileAnimations;
        PresenceSelector = new Profile.PresenceSelectorViewModel(SavePresenceAsync, _localProfile.SelectedPresence);
        _diagnostics = diagnostics;
        _serverNavigation = new ServerNavigationList((address, ct) => diagnostics.CheckAsync(address.AbsoluteUri, ct));
        ServerDetails = new Servers.ServerDetailsViewModel((address, ct) => _diagnostics.CheckAsync(address.AbsoluteUri, ct));
        ServerDetails.PropertyChanged += OnServerPanelDetailsChanged;
        _connections = connections;
        _contextManager = contextManager ?? (connections is null ? null : new ServerContextManager(connections));
        _activation = new ConnectionLinkActivation(linkService);
        _logger = logger;
        _apis = apis;
        _editors.Changed += editor => AdministrationTarget = editor;
        _editors.ReturnRequested += () =>
        {
            if (HasAdministrationWorkspaceAccess) IsAdministrationOpen = true;
        };
        _quotaMonitor = new NetworkQuotaMonitor(
            () => ReferenceEquals(_adminSession?.Owner, ActiveContext) ? _adminSession : null,
            () => IsAdministrationOpen && Administration is { ShowNetwork: true } panel ? panel.NetworkSettings : null, logger);
        _quotaMonitor.NoticeChanged += (notice, urgent) =>
        {
            IsNetworkQuotaUrgent = urgent;
            NetworkQuotaNotice = notice;
        };
        _voiceNavigation = new VoiceRoomNavigation(() => Voice, () => ActiveContext, () => VoiceNavigationChannels, _lifetime.Token);
        _voiceNavigation.SelectionChanged += RefreshVoiceNavigationSelection;
        _voiceWorkspace = new VoiceRoomWorkspace(() => ActiveContext, () => IsSelfVoiceSpeaking);
        _voiceWorkspace.RefreshRequested += RefreshRoomMediaState;
        _voiceWorkspace.SelfOpacityChanged += () => OnPropertyChanged(nameof(SelfVoiceRingOpacity));
        _profileDelivery = new ProfileDeliveryQueue(_localProfile, apis.Profiles, Contexts, _profiles, logger, _lifetime.Token);
        _networkProfiles = new NetworkServerProfiles(apis.Profiles, apis.Text, Contexts, _profileDelivery, _profiles);
        CardSession = new ProfileCardSession(apis.Profiles, _manualGameMappings, logger, () => ActiveContext,
            (key, id) => _profiles.GetValueOrDefault(key)?.GetAvatar(id) ?? new AvatarImageItem(),
            _lifetime.Token);
        CardSession.VisibilityChanged += () => OnPropertyChanged(nameof(IsProfileCardOpen));
        CardSession.EditRequested += EditProfileFromCard;
        _presenceCoordinator = new ServerPresenceCoordinator(apis.Application);
        if (connections is not null && _contextManager is not null)
        {
            _serverSessions = new ServerSessionRegistry(_contextManager, logger, _lifetime.Token,
                (context, token) => StartChatAsync(context, activate: false, token), RunConnectedSessionAsync);
            _serverSessions.Retiring += RetireProfileSession;
            _serverSessions.ActiveEntryRecovered += entry => SelectContext(entry, explicitSelection: false);
        }
        _realtimeFactory = realtimeFactory;
        _notificationService = notificationService;
        _notificationPreferences = notificationPreferences;
        _notificationSound = notificationSound;
        ProfilePasswordSettings = profileCredentialStore is null
            ? null
            : new Profile.ProfilePasswordSettingsViewModel(profileCredentialStore, _lifetime.Token);
        if (ProfilePasswordSettings is { } passwordSettings)
            passwordSettings.PropertyChanged += OnProfilePasswordSettingsChanged;
        _profileCredentialStore = profileCredentialStore;
        _newsController = new NewsFeedController(newsFeed, Contexts, IsNewsFeedEnabled, logger, _lifetime.Token,
            Strings.Culture.Name);
        Strings.CultureMessenger.Register<MainWindowViewModel, Strings.CultureChangedMessage>(this,
            static (recipient, _) => recipient.OnNewsLanguageChanged());
        _newsController.LoadingChanged += loading => IsNewsLoading = loading;
        _newsController.AvailabilityChanged += NotifyNewsAvailability;
        NewsItems = new ReadOnlyObservableCollection<NewsFeedCard>(_newsController.Items);
        _shellMessenger = shellMessenger ?? new StrongReferenceMessenger();
        ConnectionStatusText = TextValue.Resource("ConnectionEmpty");
        if (_contextManager is not null)
        {
            _contextManager.ContextAdded += OnContextAdded;
            _contextManager.ContextRemoved += OnContextRemoved;
            _contextManager.PropertyChanged += OnContextManagerPropertyChanged;
            foreach (var entry in _contextManager.Contexts) entry.PropertyChanged += OnContextEntryChanged;
        }

        InitializeShell();
        InitializeLocalProfile();
        ApplyPresenceNotificationPolicy();
        RegisterChatRequests();
    }

    /// <summary>Starts shell-owned optional services after the window has reached its first dispatcher idle.</summary>
    public void StartBackgroundServices()
    {
        if (_backgroundServicesStarted || _lifetime.IsCancellationRequested) return;
        _backgroundServicesStarted = true;
        InitializeGameActivity();
        StartActivityReporting();
        _networkSync?.Start();
    }

    public TextValue ActiveContextStatusText => ActiveContext switch
    {
        null => TextValue.Resource("SelectServer"),
        { ErrorCode: { } error } => LocalizedContextError(error),
        { IsConnected: true } => TextValue.Resource("UiConnected"),
        { } entry => TextValue.Resource($"ServerState_{entry.State}")
    };

    public Profile.ProfilePasswordSettingsViewModel? ProfilePasswordSettings { get; }
    public bool HasProfilePasswordSettings => ProfilePasswordSettings is not null;

    public ObservableCollection<ServerContextEntry> Contexts { get => _contextManager?.Contexts ?? field; } = [];

    public ServerContextEntry? ActiveContext
    {
        get => _contextManager?.ActiveContext;
        set => UiEvent.Observe(TrySelectContextAsync(value));
    }

    public bool HasChat => Chat is not null;

    private void SetConnectionStatus(string key, params object[] arguments)
    {
        SetConnectionStatus(() => TextValue.Format(TextValue.Resource(key), arguments));
    }

    private void SetConnectionStatus(Func<TextValue> formatter)
    {
        _connectionStatusFormatter = formatter;
        ConnectionStatusText = formatter();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(IsBusy):
                ConnectionForm?.RefreshAvailability();
                break;
            case nameof(Nickname):
                if (CurrentProfile is null) RefreshProfilePresentation();
                break;
        }

        base.OnPropertyChanged(e);
    }
}
