using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Projects readable, selectable moderation lists while retaining the server DTO as command identity.</summary>
public sealed partial class AutoModerationViewModel
{
    public IReadOnlyList<AutoModRuleRow> RuleRows =>
        (AutoModRuleRow[])[.. Rules.Select(value =>
            new AutoModRuleRow(value, value.Id == Editor?.Id,
                Editor is { IsDirty: true } editor && editor.Id == value.Id ? editor.Enabled : null))];

    public IReadOnlyList<AutoModEventRow> EventRows => (AutoModEventRow[])[.. Events.Select(value =>
        new AutoModEventRow(value, AuthorName(value.UserId), value.Id == SelectedEvent?.Id))];

    public string SelectedEventHeading => SelectedEvent is { } value
        ? AuthorName(value.UserId) + " · " + value.CreatedAt.ToLocalTime().ToString("g", Strings.Culture)
        : string.Empty;

    private string AuthorName(Guid userId) => _members.GetValueOrDefault(userId)?.Name ?? Strings.Get("UnknownAuthor");

    public IReadOnlyList<AutoModActionRow> SelectedEventActions =>
        (AutoModActionRow[])[.. (SelectedEvent?.Actions ?? []).Select(value => new AutoModActionRow(value))];

    public IReadOnlyList<AutoModMatchRow> SelectedEventMatches =>
        (AutoModMatchRow[])[.. (SelectedEvent?.Matches ?? []).Select(value => new AutoModMatchRow(value))];

    private void NotifyLists()
    {
        var selectedRuleId = FilterRule?.Id;
        var options = Rules.Select(value => new AutoModSelection(value.Id, value.Name))
            .Concat(Events.SelectMany(value => value.Matches)
                .Select(value => new AutoModSelection(value.RuleId, value.RuleName)))
            .DistinctBy(value => value.Id).ToArray();
        // Keep an applied historical rule filter even when its event is outside the currently visible page.
        var selected = FilterRule;
        if (selected is not null && options.All(value => value.Id != selected.Id)) options = [.. options, selected];
        RuleFilters.Clear();
        foreach (var option in options) RuleFilters.Add(option);
        FilterRule = RuleFilters.FirstOrDefault(value => value.Id == selectedRuleId);
        OnPropertyChanged(nameof(RuleRows));
        OnPropertyChanged(nameof(EventRows));
        OnPropertyChanged(nameof(SelectedEventHeading));
        OnPropertyChanged(nameof(HasTestChannels));
        OnPropertyChanged(nameof(RuleCount));
    }
}
