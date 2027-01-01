using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Servers;

public sealed partial class OfficialDiscoveryViewModel
{
    private readonly HashSet<long> _loadedIds = [];
    private readonly HashSet<string> _cursors = new(StringComparer.Ordinal);
    private CancellationTokenSource? _pageRequest;
    private ServerCatalogQuery? _query;
    private string? _nextCursor;
    private int _total;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(PageSummary), nameof(PageAction))]
    public partial bool HasPageError { get; private set; }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(PageSummary))]
    public partial bool IsLoadingMore { get; private set; }

    public bool HasMoreCatalog => _nextCursor is not null;
    public bool ShowQueryLoading => IsCatalogBusy && !HasCatalogResults;
    public TextValue PageAction => TextValue.Resource(HasPageError ? "UiRetry" : "UiShowMore");
    public TextValue PageSummary => HasPageError ? TextValue.Resource("DiscoveryPageUnavailable") :
        IsLoadingMore ? TextValue.Resource("DiscoveryLoading") :
        TextValue.Resource("UiShowingCount", CatalogResults.Count, Math.Max(CatalogResults.Count, _total));

    private ServerCatalogQuery CurrentQuery() => new(
        Query: SearchText.Trim(),
        Locale: Strings.Culture.TwoLetterISOLanguageName == "ru" ? "ru" : "en",
        Language: LanguageFilter.Length == 0 ? null : LanguageFilter,
        Categories: [.. CategoryOptions.Where(item => item.IsSelected).Select(item => item.Id)],
        Tags: [.. TagOptions.Where(item => item.IsSelected).Select(item => item.Id)],
        ActiveOnly: ActiveOnly, Sort: SelectedSort?.Id == "Newest" ? "new" : "popular");

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SearchCatalogAsync(CancellationToken cancellationToken) =>
        ReadPageAsync(CurrentQuery(), cancellationToken);

    [RelayCommand]
    private Task LoadMoreCatalogAsync() =>
        !IsCatalogBusy && _nextCursor is not null && _query is not null
            ? ReadPageAsync(_query with { Cursor = _nextCursor }, CancellationToken.None)
            : Task.CompletedTask;

    private async Task ReadPageAsync(ServerCatalogQuery query, CancellationToken cancellationToken)
    {
        if (_disposed) return;
        var append = query.Cursor is not null;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var previous = _pageRequest;
        _pageRequest = request;
        previous?.Cancel();
        IsCatalogBusy = true;
        IsLoadingMore = append;
        HasPageError = false;
        CatalogErrorKey = null;
        try
        {
            var page = await _readCatalog(query, request.Token);
            if (request.IsCancellationRequested || _pageRequest != request) return;
            if (append)
            {
                // Rankings can change while the user scrolls. Keep the first occurrence and its control.
                var added = AppendPage(page);
                // An all-duplicate page does not move the scroll extent. Advance once without a scroll
                // event, then leave the footer available instead of downloading an unbounded sequence.
                if (!added && _nextCursor is not null)
                {
                    page = await _readCatalog(query with { Cursor = _nextCursor }, request.Token);
                    if (!request.IsCancellationRequested && _pageRequest == request) AppendPage(page);
                }
            }
            else
            {
                _query = query;
                ApplyCatalogPage(page);
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            if (request.IsCancellationRequested || _pageRequest != request) return;
            if (append) HasPageError = true;
            else CatalogErrorKey = "DiscoveryCatalogUnavailable";
        }
        finally
        {
            if (_pageRequest == request)
            {
                _pageRequest = null;
                IsLoadingMore = false;
                IsCatalogBusy = false;
            }
        }
    }

    private bool AppendPage(ServerCatalogPage page)
    {
        if (page.NextCursor is { } next && _cursors.Contains(next))
            throw new InvalidDataException("The server catalog cursor repeated.");
        var rows = page.Items.Where(item => _loadedIds.Add(item.Id)).Select(item => new DiscoveryListingCard(item)).ToArray();
        CatalogResults.InsertRange(CatalogResults.Count, rows);
        _total = page.Total;
        SetContinuation(page.NextCursor);
        return rows.Length > 0;
    }

    private void SetContinuation(string? cursor)
    {
        _nextCursor = cursor;
        if (cursor is not null) _cursors.Add(cursor);
        OnPropertyChanged(nameof(HasMoreCatalog));
        OnPropertyChanged(nameof(PageSummary));
    }

    /// <summary>Replaces the first page and the global options without starting another search.</summary>
    internal void ApplyCatalogPage(ServerCatalogPage page)
    {
        var filters = page.Filters ?? throw new InvalidDataException("The first catalog page has no filters.");
        _changingFilters = true;
        try
        {
            UpdateOptions(filters);
            _loadedIds.Clear();
            _cursors.Clear();
            _total = page.Total;
            CatalogResults.ReplaceWith([.. page.Items.Where(item => _loadedIds.Add(item.Id)).Select(item => new DiscoveryListingCard(item))]);
            SetContinuation(page.NextCursor);
            HasLoadedCatalog = true;
        }
        finally { _changingFilters = false; }
        OnPropertyChanged(nameof(HasCatalogResults));
        OnPropertyChanged(nameof(ShowCatalogEmpty));
        OnPropertyChanged(nameof(ShowQueryLoading));
        OnPropertyChanged(nameof(ShowCatalogFeedback));
    }

    private void UpdateOptions(ServerCatalogFilters filters)
    {
        if (!CategoryOptions.Select(option => option.Id).SequenceEqual(filters.Categories))
        {
            var selected = CategoryOptions.Where(item => item.IsSelected).Select(item => item.Id).ToHashSet();
            CategoryOptions.ReplaceWith([.. filters.Categories.Select(id =>
                new DiscoveryFilterOption(id, "DiscoveryCategory_" + id, FiltersChanged) { IsSelected = selected.Contains(id) })]);
        }

        // Keep active filters removable even if a tag leaves the top 100 or a language disappears.
        var tags = TagOptions.Where(option => option.IsSelected).Select(option => option.Id).ToHashSet();
        var available = filters.Tags.Select(item => (Id: item.Tag, Count: (int?)item.Count))
            .Concat(tags.Except(filters.Tags.Select(item => item.Tag)).Select(tag => (Id: tag, Count: (int?)null))).ToArray();
        if (!TagOptions.Select(option => (option.Id, option.Count)).SequenceEqual(available))
            TagOptions.ReplaceWith([.. available.Select(item => new DiscoveryFilterOption(item.Id, item.Id, FiltersChanged, item.Count, literal: true)
            { IsSelected = tags.Contains(item.Id) })]);

        var language = LanguageFilter;
        var languages = filters.Languages.Append(language).Where(id => id.Length > 0).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (LanguageOptions.Count > 0 && LanguageOptions.Skip(1).Select(option => option.Id).SequenceEqual(languages)) return;
        LanguageOptions.ReplaceWith([new DiscoveryFilterOption(string.Empty, "DiscoveryAllLanguages"),
            .. languages.Select(id => new DiscoveryFilterOption(id, id.ToUpperInvariant(), literal: true))]);
        SelectedLanguage = LanguageOptions.First(option => option.Id == language);
    }
}
