using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Infrastructure.Presentation;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Owns the search state and actions for direct message history.</summary>
public sealed partial class DirectMessagesViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SearchStatus))]
    public partial IReadOnlyList<DirectMessageRow> SearchResults { get; private set; } = [];

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(Search);
    public TextValue SearchStatus => SearchResults.Count == 0
        ? TextValue.Resource("DirectMessagesSearchEmpty")
        : TextValue.Resource("ChatSearchCount", SearchResults.Count);

    private long _searchRevision;

    private void UpdateSearchResults()
    {
        var revision = ++_searchRevision;
        var query = Search.Trim();
        if (!IsSearchOpen || query.Length == 0)
        {
            SearchResults = [];
            return;
        }
        if (_lines.Length < BackgroundHistoryThreshold)
        {
            SearchResults = Messages.Reverse().Where(row => row.CanChange &&
                row.PlainText.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
            return;
        }

        SearchResults = [];
        UiEvent.Observe(SearchHistoryAsync(_lines, query, revision));
    }

    private async Task SearchHistoryAsync(HistoryLine[] lines, string query, long revision)
    {
        try
        {
            await Task.Delay(120, _lifetime);
            if (!Current()) return;
            var ids = await Task.Run(() => lines.Reverse().Where(line => !line.Message.IsMissedCall &&
                line.Message.Text.Length != 0 && line.Text.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                .Select(line => line.Message.Id).ToArray(), _lifetime);
            if (Current()) SearchResults = ids.Select(id => _rowsById[id]).ToArray();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }

        bool Current() => !_disposed && !_lifetime.IsCancellationRequested && IsSearchOpen &&
            _searchRevision == revision;
    }

    [RelayCommand]
    private void ToggleSearch()
    {
        if (Selected is null) return;

        if (IsSearchOpen)
        {
            CloseSearch();
            return;
        }

        OpenSearch();
    }

    [RelayCommand]
    private void OpenSearch()
    {
        if (Selected is null) return;
        if (IsSearchOpen) return;
        Search = string.Empty;
        IsSearchOpen = true;
        UpdateSearchResults();
    }

    [RelayCommand]
    private void CloseSearch()
    {
        IsSearchOpen = false;
        Search = string.Empty;
        SearchResults = [];
    }
}
