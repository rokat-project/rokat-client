using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Owns the audit trail filters and presentation rows for one administration workspace.</summary>
public sealed partial class AdministrationAuditViewModel : ObservableObject
{
    private static readonly Func<TextValue, string> RenderText =
        static value => LocalizationService.Current.Render(value);

    private IReadOnlyList<AdministrationAuditItem> _items = [];
    private int _sourceCount;
    private bool _hasLoadedItems;
    private bool _localizedSearchActive;

    public AdministrationAuditViewModel()
    {
        AuditPeriod = AuditPeriods[0];
        SelectedAuditAction = AuditActions[0];
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilteredAudit), nameof(HasAudit), nameof(AuditResultsSummary),
        nameof(AuditEmptyDescription), nameof(HasAuditFilters), nameof(ShowEmptyState))]
    public partial string AuditSearch { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilteredAudit), nameof(HasAudit), nameof(AuditResultsSummary),
        nameof(AuditEmptyDescription), nameof(HasAuditFilters), nameof(ShowEmptyState))]
    public partial AdministrationFilterOption? AuditPeriod { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FilteredAudit), nameof(HasAudit), nameof(AuditResultsSummary),
        nameof(AuditEmptyDescription), nameof(HasAuditFilters), nameof(ShowEmptyState))]
    public partial string AuditAction { get; set; } = string.Empty;

    [ObservableProperty] public partial AdministrationFilterOption? SelectedAuditAction { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial bool CanEdit { get; private set; }

    public IReadOnlyList<AdministrationFilterOption> AuditPeriods { get; } =
        [new("all", "AdminAnyTime"), new("today", "AdminToday"), new("week", "AdminWeek")];

    public IReadOnlyList<AdministrationFilterOption> AuditActions =>
    [
        new("", "AdminHistoryAllActions"), .. _items
            .Select(item => AdministrationAuditItem.ActionName(item.ActionKey))
            .Distinct().OrderBy(action => action, StringComparer.CurrentCulture)
            .Select(action => new AdministrationFilterOption(action, "AdminAudit" + action, "AdminHistoryOtherAction"))
    ];

    public IEnumerable<AdministrationAuditItem> FilteredAudit
    {
        get
        {
            var since = AuditPeriod?.Id switch
            {
                "today" => new DateTimeOffset(DateTime.Today),
                "week" => DateTimeOffset.Now.AddDays(-7),
                _ => DateTimeOffset.MinValue
            };
            return _items.Where(item => item.CreatedAtValue >= since &&
                                        (string.IsNullOrWhiteSpace(AuditAction) ||
                                         AdministrationAuditItem.ActionName(item.ActionKey)
                                             .Equals(AuditAction, StringComparison.Ordinal)))
                .OrderByDescending(item => item.CreatedAtValue)
                .Where(item => item.Matches(AuditSearch, _localizedSearchActive ? RenderText : null));
        }
    }

    public bool HasAudit => FilteredAudit.Any();
    public bool ShowEmptyState => _hasLoadedItems && !IsBusy && !HasAudit;

    public bool HasAuditFilters => !string.IsNullOrWhiteSpace(AuditSearch) || !string.IsNullOrWhiteSpace(AuditAction) ||
                                   AuditPeriod?.Id is "today" or "week";

    public TextValue AuditResultsSummary => TextValue.Resource("UiShowingCount", FilteredAudit.Count(),
        _sourceCount);

    public TextValue AuditEmptyDescription =>
        TextValue.Resource(_sourceCount == 0 ? "AdminFormsUxNoAudit" : "AdminFormsUxNoFilterMatches");

    partial void OnSelectedAuditActionChanged(AdministrationFilterOption? value)
    {
        AuditAction = value?.Id ?? string.Empty;
    }

    public void SetItems(IReadOnlyList<AdministrationAuditItem> items)
    {
        _items = items;
        _sourceCount = items.Count;
        _hasLoadedItems = true;
        OnPropertyChanged(nameof(AuditActions));
        RefreshAuditSearch();
    }

    public void SetBusy(bool isBusy)
    {
        IsBusy = isBusy;
        OnPropertyChanged(nameof(ShowEmptyState));
    }

    public void SetCanEdit(bool canEdit)
    {
        CanEdit = canEdit;
    }

    internal void SetLocalizedSearchActive(bool active)
    {
        if (_localizedSearchActive == active) return;
        _localizedSearchActive = active;
        if (active)
            LocalizationService.Current.PropertyChanged += OnLocalizationChanged;
        else
            LocalizationService.Current.PropertyChanged -= OnLocalizationChanged;

        RefreshAuditSearch();
    }

    private void OnLocalizationChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_localizedSearchActive && args.PropertyName == nameof(LocalizationService.Culture)) RefreshAuditSearch();
    }

    private void RefreshAuditSearch()
    {
        OnPropertyChanged(nameof(FilteredAudit));
        OnPropertyChanged(nameof(HasAudit));
        OnPropertyChanged(nameof(AuditResultsSummary));
        OnPropertyChanged(nameof(AuditEmptyDescription));
        OnPropertyChanged(nameof(ShowEmptyState));
    }

    [RelayCommand]
    private void ClearAuditFilters()
    {
        AuditSearch = AuditAction = string.Empty;
        SelectedAuditAction = AuditActions[0];
        AuditPeriod = AuditPeriods[0];
    }
}
