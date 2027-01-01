using System.Collections.Specialized;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Owns forum list reads, refresh coalescing, pagination and displayed post identities.</summary>
internal sealed class ForumListSession
{
    private CancellationTokenSource? _activeRead;
    private string? _cursor;
    private int _pagesLoaded;
    private (Guid ForumId, bool ReloadSettings)? _pendingRefresh;
    private readonly HashSet<Guid> _displayedPostIds = [];

    public bool HasMore => _cursor is not null;
    public bool Contains(Guid postId) => _displayedPostIds.Contains(postId);

    public void Invalidate()
    {
        // Cancelling pagination can synchronously release the navigation gate and drain pending work.
        ClearPending();
        var previous = _activeRead;
        _activeRead = null;
        previous?.Cancel();
    }

    public void ClearPending() => _pendingRefresh = null;

    public void QueueRefresh(Guid forumId, bool reloadSettings)
    {
        _pendingRefresh = (forumId, reloadSettings ||
            (_pendingRefresh is { ReloadSettings: true } pending && pending.ForumId == forumId));
    }

    public void RefreshPending(IForumListView view)
    {
        if (view.IsLoading || view.IsBusy || _pendingRefresh is not { } pending) return;
        _pendingRefresh = null;
        if (view.CurrentForumId == pending.ForumId)
            _ = RefreshAsync(view, preservePages: true, reloadSettings: pending.ReloadSettings);
    }

    public void Reset(IForumListView view)
    {
        _pagesLoaded = 0;
        SetCursor(view, null);
    }

    private void SetCursor(IForumListView view, string? cursor)
    {
        _cursor = cursor;
        view.NotifyPagination();
    }

    private bool IsCurrent(IForumListView view, Guid forumId, CancellationTokenSource read) =>
        _activeRead == read && !read.IsCancellationRequested && view.CurrentForumId == forumId &&
        view.IsReadable(forumId);

    public async Task RefreshAsync(IForumListView view, bool preservePages, bool reloadSettings)
    {
        if (view.Lifetime.IsCancellationRequested || view.ReadableForumId is not { } forumId) return;
        using var read = CancellationTokenSource.CreateLinkedTokenSource(view.Lifetime);
        var previous = _activeRead;
        _activeRead = read;
        view.BeginRefresh();
        var pagesToRead = preservePages ? Math.Max(1, _pagesLoaded) : 1;
        if (!preservePages) Reset(view);
        try
        {
            // Transfer ownership before cancellation can resume the previous request.
            previous?.Cancel();
            var settings = reloadSettings || view.SettingsForumId != forumId
                ? await view.ReadSettingsAsync(forumId, read.Token)
                : null;
            if (!IsCurrent(view, forumId, read)) return;
            if (settings is not null)
                view.ApplyDefaults(settings);

            // Follow fresh cursors from the head so removed or moved posts cannot leave gaps.
            var result = await ForumPageReader.ReadAsync(pagesToRead,
                cursor => view.ReadPageAsync(forumId, cursor, read.Token), () => IsCurrent(view, forumId, read));
            if (result is null) return;

            view.ReplacePage(result, settings);
            _pagesLoaded = result.PagesRead;
            SetCursor(view, result.NextCursor);
            view.NotifySettingsAvailable();
        }
        catch (OperationCanceledException) when (view.Lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (_activeRead == read && !read.IsCancellationRequested)
            {
                var accessLost = error is AppApiException { StatusCode: 403 or 404 };
                if (accessLost) Reset(view);
                view.ReportError(error, accessLost);
            }
        }
        finally
        {
            if (_activeRead == read)
            {
                _activeRead = null;
                view.EndRefresh();
                RefreshPending(view);
            }
        }
    }

    public async Task LoadMoreAsync(IForumListView view)
    {
        if (view.IsLoading || _activeRead is not null || view.Lifetime.IsCancellationRequested ||
            view.CurrentForumId is not { } forumId || _cursor is null) return;
        using var read = CancellationTokenSource.CreateLinkedTokenSource(view.Lifetime);
        _activeRead = read;
        try
        {
            var page = await ReadNextPageAsync(view, forumId, _cursor, read.Token).WaitAsync(read.Token);
            if (page is null || !IsCurrent(view, forumId, read)) return;
            view.AppendPosts(page.Posts);
            _pagesLoaded++;
            SetCursor(view, page.NextCursor);
        }
        catch (Exception) when (!IsCurrent(view, forumId, read)) { }
        finally
        {
            if (_activeRead == read) _activeRead = null;
        }
    }

    // WaitAsync releases the navigation gate promptly. Observe even a late transport failure after cancellation.
    private static async Task<ForumPostPage?> ReadNextPageAsync(IForumListView view, Guid forumId, string cursor,
        CancellationToken token)
    {
        try { return await view.ReadPageAsync(forumId, cursor, token); }
        catch (Exception) when (token.IsCancellationRequested) { return null; }
    }

    public void TrackPosts(IReadOnlyCollection<ForumPostItem> posts, NotifyCollectionChangedEventArgs args)
    {
        switch (args)
        {
            case { Action: NotifyCollectionChangedAction.Reset }:
                _displayedPostIds.Clear();
                foreach (var item in posts) _displayedPostIds.Add(item.Post.Id);
                return;
            case { Action: NotifyCollectionChangedAction.Move }:
                return;
        }
        if (args.OldItems is not null)
            foreach (ForumPostItem item in args.OldItems)
                _displayedPostIds.Remove(item.Post.Id);
        if (args.NewItems is null) return;

        foreach (ForumPostItem item in args.NewItems) _displayedPostIds.Add(item.Post.Id);
    }
}

/// <summary>Provides the forum list session with its current UI scope and presentation operations.</summary>
internal interface IForumListView
{
    Guid? CurrentForumId { get; }
    Guid? ReadableForumId { get; }
    Guid? SettingsForumId { get; }
    CancellationToken Lifetime { get; }
    bool IsLoading { get; }
    bool IsBusy { get; }
    bool IsReadable(Guid forumId);
    Task<ForumSettingsDto> ReadSettingsAsync(Guid forumId, CancellationToken token);
    Task<ForumPostPage> ReadPageAsync(Guid forumId, string? cursor, CancellationToken token);
    void BeginRefresh();
    void EndRefresh();
    void ReportError(Exception error, bool accessLost);
    void ApplyDefaults(ForumSettingsDto settings);
    void ReplacePage(ForumPageResult result, ForumSettingsDto? settings);
    void AppendPosts(IEnumerable<ForumPostDto> posts);
    void NotifyPagination();
    void NotifySettingsAvailable();
}
