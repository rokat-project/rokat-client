namespace Rokat.Desktop.Models.Administration;

/// <summary>Provides role list labels, membership counts and the assigned role color.</summary>
public sealed record AdministrationRoleRow(RoleDto Role, string Name, string? Color, int MemberCount, bool CanMove)
{
    public bool IsSelected { get; init; }
    public bool HasDraft { get; init; }
}
