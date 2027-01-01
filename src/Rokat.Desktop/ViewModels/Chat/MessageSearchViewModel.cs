using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Localization;
using Serilog;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Owns the debounced search panel, its paged results and navigation requests.</summary>
public sealed partial class MessageSearchViewModel(
    Func<string, string?, Guid?, CancellationToken, Task<MessageSearchResponse>> search,
    Func<MessageSearchHit, bool> canRead,
    Func<MessageSearchHit, CancellationToken, Task<bool>> navigate,
    Func<Guid?> forumScope,
    Func<bool> canFilterByForum,
    CancellationToken lifetimeToken)
    : ObservableObject, IDisposable
{
    private CancellationTokenSource? _searchRequest;
    private CancellationTokenSource? _navigationRequest;
    private string? _nextCursor;
    private int _version;
    private Guid? _appliedForumScope;
    private bool _disposed;

    public ObservableCollection<Models.Chat.MessageSearchItem> SearchResults { get; } = [];
    [ObservableProperty] public partial bool IsOpen { get; private set; }
    [ObservableProperty] public partial string SearchQuery { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial bool IsNavigating { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSearchFailure))]
    public partial bool IsFailed { get; private set; }

    [ObservableProperty] public partial TextValue? ResultError { get; private set; }

    public bool HasResults => SearchResults.Count != 0 || HasMore;
    public bool ShowSearchFailure => IsFailed && SearchResults.Count == 0;

    [ObservableProperty]
    public partial TextValue StatusText { get; private set; } =
        TextValue.Resource("ChatSearchMinimum");

    [ObservableProperty] public partial bool SearchCurrentForumOnly { get; set; } = true;

    public bool HasMore => _nextCursor is not null;
    public bool CanLoadMore => !_disposed && IsOpen && HasMore && !IsBusy && !IsNavigating;
    public bool CanFilterByForum { get; private set; }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SearchCurrentForumOnly) or nameof(SearchQuery))
            RestartSearch();

        base.OnPropertyChanged(e);
    }

    [RelayCommand]
    private void Toggle()
    {
        IsOpen = !IsOpen;
    }

    [RelayCommand]
    private void Close()
    {
        IsOpen = false;
    }

    partial void OnIsOpenChanged(bool value)
    {
        if (!value)
        {
            if (SearchQuery.Length != 0) SearchQuery = string.Empty;
            else RestartSearch();
            if (!SearchCurrentForumOnly) SearchCurrentForumOnly = true;
            return;
        }
        RestartSearch();
    }

    [RelayCommand(CanExecute = nameof(CanLoadMore))]
    private void LoadMore()
    {
        if (CanLoadMore && _nextCursor is { } cursor) StartSearchPage(cursor, false);
    }

    [RelayCommand]
    private void Retry()
    {
        RestartSearch();
    }

    public void RefreshScope()
    {
        if (IsNavigating) return;
        var currentScope = GetForumScope();
        CanFilterByForum = canFilterByForum();
        OnPropertyChanged(nameof(CanFilterByForum));
        if (_appliedForumScope != currentScope) RestartSearch();
    }

    private Guid? GetForumScope()
    {
        return SearchCurrentForumOnly ? forumScope() : null;
    }

    internal void CancelNavigationExcept(CancellationToken caller)
    {
        if (_navigationRequest is not { } request || request.Token == caller) return;
        CancelNavigation();
        RefreshPaging();
        if (IsOpen) RefreshScope();
    }

    private void CancelNavigation()
    {
        var request = _navigationRequest;
        _navigationRequest = null;
        request?.Cancel();
        IsNavigating = false;
    }

    private void CancelSearch()
    {
        _version++;
        _searchRequest?.Cancel();
        _searchRequest = null;
        CancelNavigation();
        IsBusy = false;
        RefreshPaging();
    }

    public void RestartSearch()
    {
        CancelSearch();
        _appliedForumScope = GetForumScope();
        CanFilterByForum = canFilterByForum();
        OnPropertyChanged(nameof(CanFilterByForum));
        SearchResults.Clear();
        _nextCursor = null;
        IsFailed = false;
        ResultError = null;
        StatusText = TextValue.Resource("ChatSearchMinimum");
        RefreshPaging();
        if (_disposed || !IsOpen || SearchQuery.Trim().Length < 3 || lifetimeToken.IsCancellationRequested) return;
        StartSearchPage(null, true);
    }

    private void RefreshPaging()
    {
        OnPropertyChanged(nameof(HasMore));
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(ShowSearchFailure));
        OnPropertyChanged(nameof(CanLoadMore));
        LoadMoreCommand.NotifyCanExecuteChanged();
    }

    private void StartSearchPage(string? cursor, bool debounce)
    {
        if (lifetimeToken.IsCancellationRequested) return;
        var source = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        _searchRequest = source;
        IsBusy = true;
        IsFailed = false;
        ResultError = null;
        if (SearchResults.Count == 0) StatusText = TextValue.Resource("ChatSearchLoading");
        RefreshPaging();
        var query = SearchQuery.Trim();
        var version = _version;
        var forumId = _appliedForumScope;
        _ = RunSearchPageAsync(query, cursor, debounce, source, version, forumId);
    }

    private async Task RunSearchPageAsync(string query, string? cursor, bool debounce,
        CancellationTokenSource source, int version, Guid? forumId)
    {
        var token = source.Token;
        MessageSearchResponse? page = null;
        var failed = false;
        try
        {
            if (debounce) await Task.Delay(350, token).ConfigureAwait(false);
            page = await search(query, cursor, forumId, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Log.Logger.WriteSafeFailure(exception, "MessageSearchPage");
            failed = true;
        }
        finally
        {
            var result = page;
            var error = failed;
            Dispatcher.UIThread.Post(() =>
            {
                var apply = !token.IsCancellationRequested && version == _version && IsOpen;
                if (ReferenceEquals(_searchRequest, source)) _searchRequest = null;
                source.Dispose();
                if (!apply) return;
                IsBusy = false;
                IsFailed = error;
                if (result is not null)
                {
                    foreach (var hit in result.Messages)
                        if (canRead(hit) && SearchResults.All(row => row.Hit.MessageId != hit.MessageId))
                            SearchResults.Add(new Models.Chat.MessageSearchItem(hit, NavigateToResultAsync));
                    _nextCursor = result.NextCursor;
                }

                if (error && SearchResults.Count > 0) ResultError = TextValue.Resource("ChatSearchFailed");
                StatusText = TextValue.Resource(ShowSearchFailure ? "ChatSearchFailed" :
                    HasMore ? "ChatSearchPartial" :
                    SearchResults.Count == 0 ? "ChatSearchNoMessages" : "ChatSearchCount", SearchResults.Count);
                RefreshPaging();
            });
        }
    }

    private async Task NavigateToResultAsync(MessageSearchHit hit)
    {
        if (_disposed || !IsOpen || IsNavigating || SearchResults.All(row => row.Hit.MessageId != hit.MessageId))
            return;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        _navigationRequest = source;
        var token = source.Token;
        var version = _version;
        IsNavigating = true;
        IsFailed = false;
        ResultError = null;
        RefreshPaging();
        try
        {
            if (await navigate(hit, token) && IsCurrentNavigation()) IsOpen = false;
            else if (IsCurrentNavigation()) ResultError = TextValue.Resource("ChatSearchUnavailable");
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Log.Logger.WriteSafeFailure(exception, "MessageSearchNavigation");
            if (IsCurrentNavigation()) ResultError = TextValue.Resource("ChatSearchUnavailable");
        }
        finally
        {
            if (ReferenceEquals(_navigationRequest, source))
            {
                _navigationRequest = null;
                IsNavigating = false;
                RefreshPaging();
                if (IsOpen) RefreshScope();
            }
        }

        return;

        bool IsCurrentNavigation()
        {
            return !token.IsCancellationRequested && version == _version && IsOpen;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelSearch();
    }
}
