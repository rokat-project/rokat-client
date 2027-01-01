using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Infrastructure.Collections;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;

namespace Rokat.Desktop.ViewModels.Files;

public sealed partial class FileCatalogViewModel
{
    [ObservableProperty] public partial string? Search { get; set; } = string.Empty;

    public BatchObservableCollection<CatalogTileItem> VisibleItems { get; } = [];
    public bool HasSearch => !string.IsNullOrWhiteSpace(Search);
    public bool ShowSearchCount => HasSearch && !Busy && Items.Count > 0;
    public bool ShowNoSearchMatches => ShowSearchCount && VisibleItems.Count == 0;
    public TextValue SearchCount => TextValue.Resource("UiCatalogSearchCount", VisibleItems.Count);

    partial void OnSearchChanged(string? value)
    {
        RefreshVisibleItems(value);
        OnPropertyChanged(nameof(HasSearch));
    }

    private void RefreshVisibleItems(string? search)
    {
        var query = search?.Trim();
        var matches = string.IsNullOrEmpty(query)
            ? Items.ToArray()
            : Items.Where(item => item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        var selection = SelectedItem;
        UpdateVisibleRange(matches);
        SelectedItem = selection is not null && matches.Contains(selection) ? selection : null;
        OnPropertyChanged(nameof(SearchCount));
        OnPropertyChanged(nameof(ShowSearchCount));
        OnPropertyChanged(nameof(ShowNoSearchMatches));
    }

    private void UpdateVisibleRange(CatalogTileItem[] matches)
    {
        var start = 0;
        var shared = Math.Min(VisibleItems.Count, matches.Length);
        while (start < shared && VisibleItems[start] == matches[start]) start++;
        if (start == shared && VisibleItems.Count == matches.Length) return;

        var suffix = 0;
        while (suffix < shared - start && VisibleItems[^(suffix + 1)] == matches[^(suffix + 1)]) suffix++;
        var removed = VisibleItems.Count - start - suffix;
        var added = matches.Length - start - suffix;
        if (removed == 0) VisibleItems.InsertRange(start, matches[start..(start + added)]);
        else if (added == 0) VisibleItems.RemoveRange(start, removed);
        else if (added == 1 && removed == 1) VisibleItems[start] = matches[start];
        else VisibleItems.ReplaceWith(matches);
    }
}
