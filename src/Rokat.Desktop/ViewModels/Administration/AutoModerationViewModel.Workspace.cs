using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Keeps rule creation, journal filtering and event details in focused workspaces without discarding drafts.</summary>
public sealed partial class AutoModerationViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRuleList))]
    public partial bool ChoosingRuleType { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowJournalList), nameof(ShowJournalDetails))]
    public partial bool JournalFiltersOpen { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowJournalList), nameof(ShowJournalDetails))]
    public partial bool JournalDetailsOpen { get; private set; }

    public bool ShowJournalList => !JournalFiltersOpen && !JournalDetailsOpen;
    public bool ShowJournalDetails => !JournalFiltersOpen && JournalDetailsOpen && HasDetails;
    public TextValue RuleCount => TextValue.Number(Rules.Count);

    public bool HasAppliedFilters => _journal.AppliedQuery is { } query &&
                                     (query.UserId.HasValue || query.RuleId.HasValue || query.Trigger.HasValue ||
                                      query.Action.HasValue ||
                                      query.From.HasValue || query.To.HasValue);

    [RelayCommand]
    private void ChooseRuleType()
    {
        if (!CanSelectRule) return;
        RuleEditorOpen = false;
        ChoosingRuleType = true;
    }

    private bool CanCreateSelectedRule(AutoModTriggerOption? option)
    {
        return option is not null && CanSelectRule && HasRuleQuota(option.Value);
    }

    [RelayCommand(CanExecute = nameof(CanCreateSelectedRule))]
    private void CreateSelectedRule(AutoModTriggerOption? option)
    {
        if (!CanCreateSelectedRule(option)) return;
        NewType = option;
        NewRule();
    }

    [RelayCommand]
    private void OpenJournalFilters()
    {
        JournalDetailsOpen = false;
        JournalFiltersOpen = true;
    }

    [RelayCommand]
    private void ReturnToJournal()
    {
        JournalDetailsOpen = false;
        JournalFiltersOpen = false;
    }

    [RelayCommand]
    private void ResumeEvent()
    {
        JournalFiltersOpen = false;
        JournalDetailsOpen = HasDetails;
    }
}
