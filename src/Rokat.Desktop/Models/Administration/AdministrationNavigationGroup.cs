using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Groups the visible server settings pages under a localized heading.</summary>
public sealed class AdministrationNavigationGroup(string nameKey, params AdministrationPage[] pages)
{
    public TextValue Name => TextValue.Resource(nameKey);
    public IReadOnlyList<AdministrationPage> Pages { get; } = pages;
}

/// <summary>Projects permission-scoped sections into one menu entry and remembers the last available tab.</summary>
public sealed partial class AdministrationPage(string? nameKey, params AdministrationTab[] tabs) : ObservableObject
{
    public string Id => Tabs[0].Section.Id;
    public TextValue Name => nameKey is null ? Tabs[0].Section.Name : TextValue.Resource(nameKey);
    public IReadOnlyList<AdministrationTab> Tabs { get; } = tabs;
    public bool HasTabs => Tabs.Count > 1;
    public AdministrationSection PrimarySection => Tabs[0].Section;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEnabled))]
    public partial AdministrationSection? Target { get; private set; }

    public bool IsEnabled => Target is not null;
    [ObservableProperty] public partial bool IsCurrent { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDraft))]
    public partial AdministrationSection? DraftSection { get; internal set; }

    public bool HasDraft => DraftSection is not null;

    internal void UpdateTarget()
    {
        var current = Tabs.FirstOrDefault(tab => tab.Section.IsCurrent);
        IsCurrent = current is not null;
        if (current is { Section.IsEnabled: true }) Target = current.Section;
        else if (Target is not { IsEnabled: true }) Target = Tabs.FirstOrDefault(tab => tab.IsEnabled)?.Section;
    }
}

/// <summary>Identifies panes that share a section's data, editor lifetime and permission checks.</summary>
public enum AdministrationPane
{
    Default,
    Bots,
    Webhooks,
    Links,
    Password,
    Rules,
    Journal,
    Limits,
    Uploads
}

/// <summary>Represents a tab in the selected page without changing the underlying server section.</summary>
public sealed partial class AdministrationTab(AdministrationSection section, string? nameKey = null,
    AdministrationPane pane = AdministrationPane.Default) : ObservableObject
{
    public AdministrationSection Section { get; } = section;
    public TextValue Name => nameKey is null ? Section.Name : TextValue.Resource(nameKey);
    public AdministrationPane Pane { get; } = pane;

    [ObservableProperty] public partial bool IsEnabled { get; internal set; }
    [ObservableProperty] public partial bool IsCurrent { get; internal set; }
}
