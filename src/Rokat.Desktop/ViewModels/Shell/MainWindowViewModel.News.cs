using System.Collections.ObjectModel;
using System.Collections.Specialized;
using CommunityToolkit.Mvvm.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Loads and presents the latest news from Rokat and subscribed servers.</summary>
public sealed partial class MainWindowViewModel
{
    private readonly NewsFeedController _newsController;
    private NewsNavigation? _pendingNewsNavigation;
    private Func<Uri, Task>? _launchOfficialNews;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNewsWorkspace), nameof(IsNewsSelected), nameof(NewsToggleText), nameof(ShowChannelConversation),
        nameof(ShowVoiceRoomWorkspace))]
    public partial bool IsNewsOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoNewsItems), nameof(IsInitialNewsLoading), nameof(IsNewsRefreshing),
        nameof(ShowNewsUnavailable), nameof(ShowNewsAvailabilityNotice))]
    public partial bool IsNewsLoading { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNewsActionError))]
    public partial TextValue? NewsActionError { get; set; }

    private bool HasJoinedServers => Contexts.Any(entry => entry.UserId != Guid.Empty);
    public bool ShowWelcomeWorkspace => !IsFullPageOpen && !IsDirectMessagesOpen && !IsServerConnecting && !HasChat && !HasJoinedServers;
    public bool ShowNewsWorkspace => !HasServerSetup && !IsFullPageOpen && !IsDirectMessagesOpen && !IsServerConnecting &&
        HasJoinedServers && (!HasChat || IsNewsOpen);
    public bool IsNewsSelected => IsNewsOpen && !IsFullPageOpen && !IsDirectMessagesOpen;
    public TextValue NewsToggleText => TextValue.Resource(IsNewsSelected ? "NewsBackToChat" : "NewsTitle");
    public bool HasNewsActionError => NewsActionError is not null;
    public bool HasNewsItems => NewsItems.Count > 0;
    public bool IsInitialNewsLoading => IsNewsLoading && !HasNewsItems;
    public bool IsNewsRefreshing => IsNewsLoading && HasNewsItems;
    public bool HasNoNewsItems => !IsNewsLoading && !HasNewsItems &&
        _newsController.Availability == NewsFeedAvailability.Current;
    public bool ShowNewsUnavailable => !IsNewsLoading && !HasNewsItems &&
        _newsController.Availability != NewsFeedAvailability.Current;
    public bool ShowNewsAvailabilityNotice => !IsNewsLoading && HasNewsItems &&
        _newsController.Availability != NewsFeedAvailability.Current;
    public TextValue NewsUnavailableTitle => TextValue.Resource(_newsController.Availability == NewsFeedAvailability.Partial
        ? "NewsPartialFailure" : "NewsLoadFailed");
    public TextValue NewsAvailabilityNotice => TextValue.Resource(_newsController.Availability == NewsFeedAvailability.Partial
        ? "NewsPartialWithItems" : "NewsRetainedItems");

    public ReadOnlyObservableCollection<NewsFeedCard> NewsItems { get; }

    [RelayCommand]
    private void ToggleNews()
    {
        if (DeferSettingsExit(ToggleNews)) return;
        NewsActionError = null;
        if (IsNewsSelected)
        {
            ReturnToServer();
            return;
        }

        InvalidateContentLinkNavigation();
        IsNewsOpen = true;
        CloseDirectMessagesWorkspace();
        CurrentPage = WorkspacePage.Main;
    }

    [RelayCommand]
    private Task RefreshNewsFeedAsync() => _newsController.RefreshAsync();

    internal void SetOfficialNewsLauncher(Func<Uri, Task>? launch) => _launchOfficialNews = launch;

    internal void UpdateNewsWindowVisibility(bool visible) => _newsController.UpdateWindowVisibility(visible);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task OpenNewsCardAsync(NewsFeedCard? card)
    {
        if (card?.Link is { } address) return _launchOfficialNews?.Invoke(address) ?? Task.CompletedTask;
        return card?.ActivityLink is not null && OpenNewsActivityCommand.CanExecute(card)
            ? OpenNewsActivityCommand.ExecuteAsync(card)
            : Task.CompletedTask;
    }

    [RelayCommand]
    private async Task OpenNewsActivityAsync(NewsFeedCard? card)
    {
        if (card is not { ActivityLink: { } link, ServerInstanceId: { } instanceId }) return;
        NewsActionError = null;
        var entry = Contexts.FirstOrDefault(value => value.InstanceId == instanceId &&
                                                     value.ServerAddress == link.ServerAddress);
        if (entry is null || _contextManager is null)
        {
            NewsActionError = TextValue.Resource("ContentLinkServerUnavailable");
            return;
        }

        try
        {
            var navigation = new NewsNavigation(entry.Key, link, ActiveContext, BeginContentLinkNavigation());
            if (!entry.IsConnected)
            {
                var connectionLink = new ConnectionLinkParser().Build(new ConnectionLink(entry.ServerAddress, null,
                    entry.Context.PendingConnectionLinkCode));
                await ActivateCoreAsync(connectionLink, navigation);
                return;
            }

            await OpenConnectedNewsAsync(entry.Context, navigation, _lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.WriteSafeFailure(exception, "OpenNewsActivity");
            if (ShowNewsWorkspace) NewsActionError = TextValue.Resource("ContentLinkServerUnavailable");
        }
    }

    /// <summary>Prepares the target in the background and lets the verified link select its server and chat.</summary>
    private async Task<bool> OpenConnectedNewsAsync(ServerContext context, NewsNavigation navigation,
        CancellationToken cancellationToken)
    {
        await StartContextSessionAsync(context);
        await StartChatAsync(context, activate: false, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (navigation.Generation != _contentLinkNavigationGeneration ||
            !ReferenceEquals(navigation.Origin, ActiveContext) || !IsCurrentChatContext(context)) return false;

        if (await NavigateContentLinkAsync(navigation.Link, navigation.Generation, cancellationToken))
        {
            IsNewsOpen = false;
            return true;
        }

        if (ReferenceEquals(navigation.Origin, ActiveContext) && _contentLinkNavigationGeneration == navigation.Generation)
            NewsActionError = TextValue.Resource("ContentLinkUnavailable");
        return false;
    }

    private void OnNewsLanguageChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) Update();
        else Dispatcher.UIThread.Post(Update);

        void Update() => _newsController.UpdateLanguage(Strings.Culture.Name);
    }

    private void OnNewsContextsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        var wasVisible = _newsController.WorkspaceVisible;
        _newsController.Prune();
        OnPropertyChanged(nameof(ShowWelcomeWorkspace));
        OnPropertyChanged(nameof(ShowWorkspaceIllustration));
        OnPropertyChanged(nameof(ShowNewsWorkspace));
        if (wasVisible && _newsController.WorkspaceVisible) _ = RefreshNewsFeedAsync();
    }

    private void OnNewsItemsChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        OnPropertyChanged(nameof(HasNewsItems));
        OnPropertyChanged(nameof(IsNewsRefreshing));
        OnPropertyChanged(nameof(IsInitialNewsLoading));
        NotifyNewsAvailability();
    }

    private void NotifyNewsAvailability()
    {
        OnPropertyChanged(nameof(HasNoNewsItems));
        OnPropertyChanged(nameof(ShowNewsUnavailable));
        OnPropertyChanged(nameof(ShowNewsAvailabilityNotice));
        OnPropertyChanged(nameof(NewsUnavailableTitle));
        OnPropertyChanged(nameof(NewsAvailabilityNotice));
    }

    private sealed record NewsNavigation(ServerContextKey Source, ContentLink Link, ServerContextEntry? Origin,
        long Generation);
}
