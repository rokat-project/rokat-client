using CommunityToolkit.Mvvm.ComponentModel;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Retains a participant role draft and the last assignment accepted by the server.</summary>
public sealed partial class UserAdminRoleChoice(RoleDto role, bool assigned, bool canManage = true) : ObservableObject
{
    public RoleDto Role { get; } = role;
    public string Name => Role.Name;

    public bool CanChange => canManage && Role.Id != BuiltInRoleIds.Creator && Role.Id != BuiltInRoleIds.Everyone;

    public bool Original { get; private set; } = assigned;
    [ObservableProperty] public partial bool Assigned { get; set; } = assigned;

    public void SetOriginal(bool value)
    {
        Original = value;
        Assigned = value;
    }
}
