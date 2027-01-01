using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Owns ban list filters and rows for one administration workspace.</summary>
public sealed partial class AdministrationBansViewModel : ObservableObject
{
    private IReadOnlyList<AdministrationBanItem> _items = [];
    private bool _hasLoadedItems;

    public AdministrationBansViewModel()
    {
        BanFilter = BanFilters[0];
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilteredBans), nameof(HasBans), nameof(BanResultsSummary),
        nameof(BansEmptyDescription), nameof(HasBanFilters), nameof(ShowEmptyState))]
    public partial string BanSearch { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilteredBans), nameof(HasBans), nameof(BanResultsSummary),
        nameof(BansEmptyDescription), nameof(HasBanFilters), nameof(ShowEmptyState))]
    public partial AdministrationFilterOption? BanFilter { get; set; }

    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial bool CanEdit { get; private set; }

    public IReadOnlyList<AdministrationFilterOption> BanFilters { get; } =
        [new("active", "AdminActiveBans"), new("all", "AdminAllBans"), new("inactive", "AdminInactiveBans")];

    public IEnumerable<AdministrationBanItem> FilteredBans => _items.Where(ban =>
        (BanFilter?.Id ?? "active") switch { "active" => ban.IsActive, "inactive" => !ban.IsActive, _ => true } &&
        (string.IsNullOrWhiteSpace(BanSearch) ||
         ban.SearchText.Contains(BanSearch.Trim(), StringComparison.OrdinalIgnoreCase)));

    public bool HasBans => FilteredBans.Any();
    public bool ShowEmptyState => _hasLoadedItems && !IsBusy && !HasBans;
    public bool HasBanFilters => !string.IsNullOrWhiteSpace(BanSearch) || BanFilter?.Id is "all" or "inactive";

    public TextValue BanResultsSummary => TextValue.Resource("UiShowingCount", FilteredBans.Count(),
        _items.Count);

    public TextValue BansEmptyDescription =>
        TextValue.Resource(_items.Count == 0 ? "AdminFormsUxNoBans" : "AdminFormsUxNoFilterMatches");

    public void SetItems(IReadOnlyList<AdministrationBanItem> items)
    {
        _items = items;
        _hasLoadedItems = true;
        RefreshRows();
    }

    public void SetBusy(bool value)
    {
        IsBusy = value;
        OnPropertyChanged(nameof(ShowEmptyState));
    }

    public void SetCanEdit(bool value)
    {
        CanEdit = value;
    }

    private void RefreshRows()
    {
        foreach (var name in new[]
                 {
                     nameof(FilteredBans), nameof(HasBans), nameof(BanResultsSummary), nameof(BansEmptyDescription)
                 }) OnPropertyChanged(name);
        OnPropertyChanged(nameof(ShowEmptyState));
    }

    [RelayCommand]
    private void ClearBanFilters()
    {
        BanSearch = string.Empty;
        BanFilter = BanFilters[0];
    }
}
