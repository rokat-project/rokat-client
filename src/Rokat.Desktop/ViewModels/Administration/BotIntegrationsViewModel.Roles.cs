using System.Collections.ObjectModel;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Offers only the administrator-delegable roles that this installation may assign to people.</summary>
public sealed partial class BotIntegrationsViewModel
{
    private IReadOnlyList<RoleDto> _grantRoles = [];
    public ObservableCollection<Models.Administration.BotRoleChoice> ManageableRoles { get; } = [];
    public bool HasManageableRoles => Permissions.Any(item => item is { Permission: "roles.assign", Selected: true });

    private void ApplyRoleEditor(IReadOnlyList<Guid> approved)
    {
        ManageableRoles.Clear();
        foreach (var role in _grantRoles)
        {
            var choice = new Models.Administration.BotRoleChoice(role.Id, role.Name, approved.Contains(role.Id), role.Color);
            choice.PropertyChanged += (_, _) => RefreshPresentation();
            ManageableRoles.Add(choice);
        }

        OnPropertyChanged(nameof(HasManageableRoles));
    }

    private Guid[] SelectedManageableRoles()
    {
        return HasManageableRoles
            ? [.. ManageableRoles.Where(role => role.Selected).Select(role => role.Id)]
            : [];
    }
}
