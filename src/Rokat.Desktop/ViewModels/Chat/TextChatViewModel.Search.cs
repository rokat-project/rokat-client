using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Connections;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Creates the chat search panel on demand and supplies its channel-scoped operations.</summary>
public sealed partial class TextChatViewModel
{
    private CancellationToken? _forumSearchNavigation;
    private bool IsNavigatingToForumResult => _forumSearchNavigation is { IsCancellationRequested: false };

    public MessageSearchViewModel? SearchPanel { get; private set; }
    public bool IsSearchOpen => SearchPanel?.IsOpen == true;

    private void RestartSearch()
    {
        // Opening a result can retire its source scope while the destination topic is being committed.
        // Preserve that intentional navigation; RefreshScope will reconcile the destination afterwards.
        if (IsNavigatingToForumResult) return;
        SearchPanel?.RestartSearch();
    }

    internal void DeactivatePanels()
    {
        _botPanelsDeactivated = true;
        ResetBotCommandScope();
        CancelSearch();
        ClosePinsPanel();
        NotificationSettings = null;
    }

    [RelayCommand]
    private void ToggleSearch()
    {
        if (SearchPanel is null)
        {
            SearchPanel = new MessageSearchViewModel(SearchMessagesAsync, CanReadSearchHit,
                NavigateToSearchHitAsync, CurrentSearchForumScope,
                () => IsForumList || IsForumTopic, _lifetimeToken);
            SearchPanel.PropertyChanged += OnSearchPanelPropertyChanged;
            OnPropertyChanged(nameof(SearchPanel));
        }

        SearchPanel.ToggleCommand.Execute(null);
    }

    private Task<MessageSearchResponse> SearchMessagesAsync(string query, string? cursor, Guid? forumId,
        CancellationToken cancellationToken)
    {
        var api = _apis.Search;
        return forumId is { } forum
            ? _forumApi.SearchForumMessagesAsync(ServerAddress, _featureAccessToken, forum, query, cursor,
                cancellationToken)
            : api.SearchMessagesAsync(ServerAddress, _featureAccessToken, query, cursor, cancellationToken);
    }

    private Guid? CurrentSearchForumScope()
    {
        return SearchPanel?.SearchCurrentForumOnly != false
            ? SelectedSummary switch
            {
                { Type: ChannelType.Forum } forum => forum.Id,
                { Type: ChannelType.ForumPost } post => post.CategoryId,
                _ => null
            }
            : null;
    }

    private bool CanReadSearchHit(MessageSearchHit hit)
    {
        return _coordinator.IsChannelReadable(hit.ChannelId) ||
               hit.ForumId is { } forum &&
               _coordinator.IsChannelReadable(forum) &&
               _coordinator.GetChannelPermissions(forum)
                   .HasFlag(ChannelPermission.ReadForumHistory);
    }

    private async Task<bool> NavigateToSearchHitAsync(MessageSearchHit hit, CancellationToken cancellationToken)
    {
        if (hit.ForumId is { } forumId)
        {
            _forumSearchNavigation = cancellationToken;
            try
            {
                return await NavigateContentLinkAsync(new ContentLink(ServerAddress, hit.ChannelId, forumId,
                    hit.MessageId), cancellationToken);
            }
            finally
            {
                if (_forumSearchNavigation == cancellationToken) _forumSearchNavigation = null;
            }
        }

        var startingChannel = SelectedSummary?.Id;
        if (Channels.All(row => row.Summary.Id != hit.ChannelId || !row.IsSelectable) || !CanReadSearchHit(hit))
            return false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeToken, cancellationToken);
        var token = linked.Token;
        if (token.IsCancellationRequested) return false;
        BeginMessageNavigation(linked, cancellationToken);
        try
        {
            // Verify the result is still available before leaving the channel that was current when it was opened.
            var message = await _coordinator.LoadMessageContextAsync(hit.ChannelId, hit.MessageId, token);
            if (token.IsCancellationRequested || SelectedSummary?.Id != startingChannel ||
                !_coordinator.IsChannelReadable(hit.ChannelId) || message is null || message.IsDeleted ||
                !CanReadSearchHit(hit)) return false;
            var channel = Channels.FirstOrDefault(row => row.Summary.Id == hit.ChannelId && row.IsSelectable);
            if (channel is null) return false;
            var approval = await PrepareToLeaveEditorsAsync(hit.ChannelId, () => !token.IsCancellationRequested &&
                    SelectedSummary?.Id == startingChannel && _coordinator.IsChannelReadable(hit.ChannelId) &&
                    CanReadSearchHit(hit));
            if (approval is null) return false;
            CommitEditorLeave(approval);
            var switchingChannel = SelectedSummary?.Id != hit.ChannelId;
            _selectionMessageNavigationId = switchingChannel ? message.MessageId : null;
            try
            {
                SelectedChannelItem = channel;
            }
            finally
            {
                _selectionMessageNavigationId = null;
            }
            // Switching channels can start a tail restore from the view; return the loaded window to the hit.
            if (switchingChannel)
            {
                await RestoreHistoryPositionAsync(hit.ChannelId, message.Sequence, token);
                if (token.IsCancellationRequested || SelectedSummary?.Id != hit.ChannelId ||
                    !_coordinator.IsChannelReadable(hit.ChannelId)) return false;
            }
            RefreshMessages();
            SetLocatedMessage(message.MessageId);
            NotifyMessageNavigation(message.MessageId);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            EndMessageNavigation(linked);
        }
    }

    private void RefreshSearchScope()
    {
        SearchPanel?.RefreshScope();
    }

    private void OnSearchPanelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(MessageSearchViewModel.IsOpen)) return;
        OnPropertyChanged(nameof(IsSearchOpen));
    }

    private void CancelSearch()
    {
        if (SearchPanel is not null) SearchPanel.PropertyChanged -= OnSearchPanelPropertyChanged;
        SearchPanel?.Dispose();
        SearchPanel = null;
        OnPropertyChanged(nameof(SearchPanel));
        OnPropertyChanged(nameof(IsSearchOpen));
    }
}
