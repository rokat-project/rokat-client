using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Localization;
using Rokat.Client.Core.News;
using Rokat.Client.Core.Transport;
using Rokat.Contracts.Protocol;
using Rokat.Desktop.Infrastructure.Collections;
using Rokat.Desktop.Infrastructure.Presentation;
using Serilog;

namespace Rokat.Desktop.ViewModels.Shell;

internal enum NewsFeedAvailability { Current, Partial, Unavailable }

/// <summary>Combines subscribed news sources, replacing only the latest visible feed after each refresh.</summary>
internal sealed class NewsFeedController : IDisposable
{
    private const int NewsFeedLimit = 100;
    private static readonly TimeSpan AutoRefreshInterval = TimeSpan.FromMinutes(1);
    private readonly NewsFeedClient? _feed;
    private readonly IReadOnlyCollection<ServerContextEntry> _contexts;
    private readonly Func<ServerContextEntry, bool> _subscribed;
    private readonly ILogger _logger;
    private readonly CancellationToken _lifetime;
    private readonly NewsAttachmentPreviewReader? _preview;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _refresh;
    private PeriodicTimer? _autoRefreshTimer;
    private bool _workspaceSelected;
    private bool _windowVisible = true;
    private bool _ready;
    private bool _disposed;
    private string _language;

    public NewsFeedController(NewsFeedClient? feed, IReadOnlyCollection<ServerContextEntry> contexts,
        Func<ServerContextEntry, bool> subscribed, ILogger logger, CancellationToken lifetime,
        string language = ClientLanguage.Default, TimeProvider? timeProvider = null)
    {
        _feed = feed;
        _contexts = contexts;
        _subscribed = subscribed;
        _logger = logger;
        _lifetime = lifetime;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _language = ClientLanguage.Normalize(language);
        if (feed is not null) _preview = new NewsAttachmentPreviews(feed, IsCurrentCard, lifetime).ReadAsync;
    }

    public BatchObservableCollection<NewsFeedCard> Items { get; } = [];
    public bool WorkspaceVisible { get; private set; }
    public event Action<bool>? LoadingChanged;
    public NewsFeedAvailability Availability { get; private set; }
    public event Action? AvailabilityChanged;

    public void Start(bool visible)
    {
        if (_disposed) return;
        _ready = true;
        _workspaceSelected = visible;
        UpdateEffectiveVisibility(refreshOnStart: true);
    }

    public void UpdateVisibility(bool visible)
    {
        _workspaceSelected = visible;
        UpdateEffectiveVisibility();
    }

    public void UpdateWindowVisibility(bool visible)
    {
        _windowVisible = visible;
        UpdateEffectiveVisibility();
    }

    private void UpdateEffectiveVisibility(bool refreshOnStart = false)
    {
        if (_disposed) return;
        var wasVisible = WorkspaceVisible;
        WorkspaceVisible = _workspaceSelected && _windowVisible;
        if (!WorkspaceVisible)
        {
            _refresh?.Cancel();
            StopAutoRefresh();
            return;
        }

        if (!_ready || _feed is null || _lifetime.IsCancellationRequested) return;
        if (_autoRefreshTimer is null)
        {
            var timer = new PeriodicTimer(AutoRefreshInterval, _timeProvider);
            _autoRefreshTimer = timer;
            UiEvent.Observe(AutoRefreshAsync(timer));
        }

        if (!wasVisible || refreshOnStart) _ = RefreshAsync();
    }

    private void StopAutoRefresh()
    {
        var timer = _autoRefreshTimer;
        _autoRefreshTimer = null;
        timer?.Dispose();
    }

    private async Task AutoRefreshAsync(PeriodicTimer timer)
    {
        try
        {
            // Stop the timer even if the UI dispatcher is no longer running during shutdown.
            using (timer)
            using (_lifetime.Register(timer.Dispose))
            {
                while (await timer.WaitForNextTickAsync())
                {
                    if (!ReferenceEquals(_autoRefreshTimer, timer) ||
                        !WorkspaceVisible || _lifetime.IsCancellationRequested) break;

                    // A periodic tick never supersedes any in-flight user or automatic refresh.
                    if (_refresh is null) UiEvent.Observe(RefreshAsync());
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_autoRefreshTimer, timer)) _autoRefreshTimer = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ready = false;
        WorkspaceVisible = false;
        StopAutoRefresh();
        _refresh?.Cancel();
    }
    /// <summary>Discards only the locale-bound official cards and cancels any superseded read.</summary>
    public void UpdateLanguage(string language)
    {
        var normalized = ClientLanguage.Normalize(language);
        if (_disposed || _language == normalized || _lifetime.IsCancellationRequested) return;
        _language = normalized;
        _refresh?.Cancel();
        if (Items.Any(card => card.IsOfficial))
            ApplyCards((NewsFeedCard[])[.. Items.Where(card => !card.IsOfficial)]);
        _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        if (_feed is not { } feed || !_ready || !WorkspaceVisible || _lifetime.IsCancellationRequested) return;
        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _refresh?.Cancel();
        _refresh = refresh;
        var token = refresh.Token;
        var language = _language;
        var entered = false;
        try
        {
            await _gate.WaitAsync(token);
            entered = true;
            LoadingChanged?.Invoke(true);
            Prune();
            using var concurrency = new SemaphoreSlim(4, 4);
            var reads = _contexts.Where(CanReadServerNews)
                .Select(entry => ReadSourceAsync(feed, entry, language, concurrency, token)).ToList();
            if (feed.HasOfficialSource) reads.Add(ReadSourceAsync(feed, null, language, concurrency, token));

            var results = await Task.WhenAll(reads);
            token.ThrowIfCancellationRequested();
            if (!WorkspaceVisible || _language != language) return;
            var sources = results.Where(source => !source.Skipped && (source.ServerEntry is not { } entry ||
                IsCurrentNewsServer(entry, source.ServerAddress, source.InstanceId, source.ServerUserId))).ToArray();
            var failures = sources.Count(source => source.Unavailable);
            SetAvailability(failures == 0 ? NewsFeedAvailability.Current :
                failures == sources.Length ? NewsFeedAvailability.Unavailable : NewsFeedAvailability.Partial);

            // Retain only cards of a still-current, subscribed source after a transient failure.
            // A successful empty response, a permission revocation or an invalid response replaces the old cards.
            var retained = Items.Where(card => sources.Any(source => source.RetainPrevious &&
                (source.ServerEntry is null ? card.IsOfficial :
                    ReferenceEquals(source.ServerEntry, card.ServerEntry) &&
                    card.ServerAddress == source.ServerAddress && card.ServerInstanceId == source.InstanceId &&
                    card.ServerUserId == source.ServerUserId)));
            var current = Items.ToLookup(card => (card.ServerInstanceId, card.Id));
            var fresh = SelectRecentNews(sources, _preview, current);
            var merged = fresh.Concat(retained)
                .OrderByDescending(card => card.PublishedAtUtc).ThenBy(card => card.ServerInstanceId)
                .ThenBy(card => card.Id).Take(NewsFeedLimit).ToArray();
            ApplyCards(merged);
            // Recheck realised previews even if no bindings changed. A retained failed source
            // is not a successful refresh and should not start more reads.
            foreach (var card in fresh)
                if (current[(card.ServerInstanceId, card.Id)].Contains(card) && Items.Contains(card))
                    foreach (var attachment in card.Attachments) attachment.Revalidate();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_refresh, refresh))
            {
                _refresh = null;
                LoadingChanged?.Invoke(false);
            }
            if (entered) _gate.Release();
        }
    }

    private async Task<NewsSourceResult> ReadSourceAsync(NewsFeedClient feed, ServerContextEntry? entry,
        string language, SemaphoreSlim concurrency, CancellationToken token)
    {
        var key = entry?.Key;
        var userId = entry?.UserId;
        var name = entry?.ServerName ?? "Rokat";
        IReadOnlyList<NewsItem> items;
        var unavailable = false;
        var retain = false;
        var skipped = false;
        // Queued sources can change profiles before a slot opens. Start reads on the dispatcher.
        await concurrency.WaitAsync(token);
        try
        {
            if (entry is null)
            {
                var read = await feed.ReadOfficialResultAsync(language, token).ConfigureAwait(false);
                items = read.Items;
                unavailable = !read.IsCurrent;
            }
            else if (entry.Key == key && entry.UserId == userId)
                items = await feed.ReadServerAsync(entry, token);
            else
            {
                items = [];
                skipped = true;
            }
        }
        catch (Exception exception)
        {
            token.ThrowIfCancellationRequested();
            _logger.WriteSafeFailure(exception, entry is null ? "NewsFeedOfficial" : "NewsFeedServer",
                instanceId: key?.InstanceId);
            items = [];
            unavailable = true;
            retain = CanRetainAfter(exception);
        }
        finally { concurrency.Release(); }

        if (entry is not null && (entry.Key != key || entry.UserId != userId))
        {
            items = [];
            skipped = true;
        }
        return new NewsSourceResult(name, key?.InstanceId, items, key?.ServerAddress, userId, entry,
            unavailable, retain, skipped);
    }

    private void SetAvailability(NewsFeedAvailability value)
    {
        if (Availability == value) return;
        Availability = value;
        AvailabilityChanged?.Invoke();
    }

    private static bool CanRetainAfter(Exception error) => error switch
    {
        AppApiException { StatusCode: 401 or 403 } or
        AppApiException { ServerCode: ApiErrorCodes.Forbidden or ApiErrorCodes.SessionExpired or ApiErrorCodes.SessionRevoked } => false,
        AppApiException { Code: AppApiError.Unreachable or AppApiError.Timeout } => true,
        AppApiException { StatusCode: 408 or 429 or >= 500 and <= 599 } => true,
        IOException or TimeoutException => true,
        _ => false
    };

    private bool IsCurrentCard(NewsFeedCard card) =>
        Items.Contains(card) && card.ServerEntry is { } entry &&
        IsCurrentNewsServer(entry, card.ServerAddress, card.ServerInstanceId, card.ServerUserId);

    private bool IncludesServerNews(ServerContextEntry entry) =>
        !entry.SetupRequired && entry.UserId != Guid.Empty && _subscribed(entry);

    private bool CanReadServerNews(ServerContextEntry entry) => entry.IsEnabled && IncludesServerNews(entry);

    private bool IsCurrentNewsServer(ServerContextEntry entry, Uri? address, Guid? instanceId, Guid? userId) =>
        entry.ServerAddress == address && entry.InstanceId == instanceId && entry.UserId == userId &&
        _contexts.Contains(entry) && CanReadServerNews(entry);

    internal static NewsFeedCard[] SelectRecentNews(IEnumerable<NewsSourceResult> sources,
        NewsAttachmentPreviewReader? readPreview = null,
        ILookup<(Guid?, Guid), NewsFeedCard>? current = null) =>
        [.. sources.SelectMany(source => source.Items.Select(item => (Source: source, Item: item)))
            .OrderByDescending(entry => entry.Item.PublishedAtUtc).ThenBy(entry => entry.Source.InstanceId)
            .ThenBy(entry => entry.Item.Id).Take(NewsFeedLimit)
            .Select(entry => current?[(entry.Source.InstanceId, entry.Item.Id)]
                .FirstOrDefault(card => card.Matches(entry.Item, entry.Source)) ??
                new NewsFeedCard(entry.Item, entry.Source.Name, entry.Source.InstanceId,
                entry.Source.ServerAddress, entry.Source.ServerUserId, readPreview,
                entry.Source.ServerEntry))];

    private void ApplyCards(IReadOnlyList<NewsFeedCard> cards)
    {
        if (Items.SequenceEqual(cards)) return;
        var retained = cards.ToHashSet();
        if (!Items.Any(retained.Contains))
        {
            Items.ReplaceWith(cards);
            return;
        }

        for (var i = Items.Count - 1; i >= 0; i--)
            if (!retained.Contains(Items[i])) Items.RemoveAt(i);
        for (var i = 0; i < cards.Count; i++)
        {
            var card = cards[i];
            if (i < Items.Count && ReferenceEquals(Items[i], card)) continue;
            var old = Items.IndexOf(card);
            if (old < 0) Items.Insert(i, card);
            else Items.Move(old, i);
        }
    }

    public void Prune()
    {
        var subscriptions = _contexts.Where(IncludesServerNews).Select(entry => entry.InstanceId).ToHashSet();
        var remaining = Items.Where(card => card.ServerEntry is { } entry
            ? IsCurrentNewsServer(entry, card.ServerAddress, card.ServerInstanceId, card.ServerUserId)
            : card.IsOfficial || card.ServerInstanceId is not { } id || subscriptions.Contains(id)).ToArray();
        if (remaining.Length < Items.Count) ApplyCards(remaining);
    }

    public void Forget(Guid instanceId)
    {
        _refresh?.Cancel();
        if (Items.Any(card => card.ServerInstanceId == instanceId))
            ApplyCards((NewsFeedCard[])[.. Items.Where(card => card.ServerInstanceId != instanceId)]);
    }

    internal sealed record NewsSourceResult(
        string Name,
        Guid? InstanceId,
        IReadOnlyList<NewsItem> Items,
        Uri? ServerAddress = null,
        Guid? ServerUserId = null,
        ServerContextEntry? ServerEntry = null, bool Unavailable = false, bool RetainPrevious = false, bool Skipped = false);
}
