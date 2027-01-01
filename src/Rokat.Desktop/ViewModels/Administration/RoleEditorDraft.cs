namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Keeps one role edit and its input limits independent of the selected editor controls.</summary>
internal sealed record RoleEditorDraft(string Name, decimal Position, ChannelPermission Permissions, string Color = "")
{
    public bool IsProfileValid => Name.Trim().Length is > 0 and <= 128 &&
                                  AdministrationViewModel.IsRoleColorValid(Color);
    public bool IsValid => IsProfileValid && AdministrationViewModel.IsWholeNumber(Position, 0);
}
