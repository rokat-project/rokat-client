using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Presents a server settings navigation item with the same selection state as personal settings tabs.</summary>
public sealed partial class AdministrationSection(string id, string nameKey) : ObservableObject
{
    public string Id { get; } = id;
    private string NameKey { get; } = nameKey;
    public TextValue Name => TextValue.Resource(NameKey);
    public TextValue DraftHint => HasDraft ? TextValue.Resource("UiUnsavedChanges") : string.Empty;
    public TextValue NavigationHint => TextValue.Join(". ", DraftHint,
        HasPendingApprovals ? TextValue.Resource("BotPendingApprovalCount", PendingApprovals) : string.Empty);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingApprovals), nameof(NavigationHint))]
    public partial int PendingApprovals { get; internal set; }
    public bool HasPendingApprovals => PendingApprovals > 0;
    [ObservableProperty] public partial bool IsCurrent { get; internal set; }
    [ObservableProperty] public partial bool IsEnabled { get; internal set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DraftHint), nameof(NavigationHint))]
    public partial bool HasDraft { get; internal set; }
}
