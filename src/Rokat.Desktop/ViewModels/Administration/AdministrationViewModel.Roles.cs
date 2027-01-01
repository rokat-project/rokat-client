using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Administration;
using Rokat.Desktop.Infrastructure.Collections;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Manages role list navigation, color drafts, duplication and staged ordering.</summary>
public sealed partial class AdministrationViewModel
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRoleList), nameof(RoleRows))]
    public partial bool IsRoleEditorOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRoleList), nameof(RoleRows))]
    [NotifyPropertyChangedFor(nameof(MembersRole), nameof(RoleMembers), nameof(HasRoleMembers))]
    public partial bool IsRoleMembersOpen { get; set; }

    public RoleDto? MembersRole => IsRoleMembersOpen ? SelectedRole : null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RoleMembers), nameof(HasRoleMembers), nameof(RoleMembersEmptyDescription))]
    public partial string RoleMemberSearch { get; set; } = string.Empty;

    public bool ShowRoleList => !IsRoleEditorOpen && !IsRoleMembersOpen;

    public IReadOnlyList<AdministrationRoleRow> RoleRows
    {
        get
        {
            var activeRoleId = ShowRoleList ? null : SelectedRole?.Id;
            var drafts = AllRoleDrafts().Select(item => item.Id).ToHashSet();
            var users = _snapshot?.Users ?? [];
            var memberCounts = users.SelectMany(user => user.RoleIds.Distinct()).GroupBy(roleId => roleId)
                .ToDictionary(group => group.Key, group => group.Count());
            return (AdministrationRoleRow[])[.. Roles.Where(role => role.Id == CreatorRoleId)
                .Concat(Roles.Where(role => role.Id != CreatorRoleId)).Select(role =>
                {
                    var draft = role.Id == SelectedRole?.Id
                        ? CurrentRoleDraft
                        : _roleWorkspace.Restore(role.Id);
                    return new AdministrationRoleRow(role, draft?.Name ?? role.Name, draft?.Color ?? role.Color,
                        role.Id == EveryoneRoleId ? users.Count : memberCounts.GetValueOrDefault(role.Id),
                        CanEditRoleDefinition(role))
                    {
                        IsSelected = role.Id == activeRoleId,
                        HasDraft = drafts.Contains(role.Id)
                    };
                })];
        }
    }

    public IEnumerable<AdministrationUserDto> RoleMembers => (_snapshot?.Users ?? [])
        .Where(user => MembersRole is { } role && (role.Id == EveryoneRoleId || user.RoleIds.Contains(role.Id)) &&
                       (string.IsNullOrWhiteSpace(RoleMemberSearch) ||
                        user.DisplayName.Contains(RoleMemberSearch.Trim(), StringComparison.OrdinalIgnoreCase)))
        .OrderBy(user => user.DisplayName, StringComparer.CurrentCulture);

    public bool HasRoleMembers => RoleMembers.Any();
    public TextValue RoleMembersEmptyDescription => TextValue.Resource(string.IsNullOrWhiteSpace(RoleMemberSearch)
        ? "AdminRoleMembersEmpty" : "AdminRoleMembersNoMatches");
    public TextValue RoleListTitle => TextValue.Resource("AdminRolesCount", Roles.Count);
    public TextValue RoleMembersTitle => TextValue.Resource("AdminRoleMemberTotal", SelectedRole is { } role
        ? (_snapshot?.Users ?? []).Count(user => role.Id == EveryoneRoleId || user.RoleIds.Contains(role.Id))
        : 0);

    internal static bool IsRoleColorValid(string color)
    {
        return string.IsNullOrWhiteSpace(color) || IsAccentColor(color);
    }

    [RelayCommand]
    private void EditRole(RoleDto? role)
    {
        if (role is null || !CanEdit) return;
        SelectedRole = Roles.FirstOrDefault(item => item.Id == role.Id);
        IsRoleMembersOpen = false;
        IsRoleEditorOpen = true;
    }

    [RelayCommand]
    private void ShowRoleMembers(RoleDto? role)
    {
        if (role is null || !CanEdit || !Roles.Contains(role)) return;
        SelectedRole = role;
        RoleMemberSearch = string.Empty;
        IsRoleEditorOpen = false;
        IsRoleMembersOpen = true;
    }

    [ObservableProperty] public partial bool IsRoleExitConfirmationOpen { get; set; }

    [RelayCommand]
    private void RequestNewRoleExit()
    {
        if (HasRoleDraftChanges) IsRoleExitConfirmationOpen = true;
        else CloseNewRole();
    }

    [RelayCommand]
    private void KeepRoleEditing() => IsRoleExitConfirmationOpen = false;

    [RelayCommand]
    private void DiscardNewRole()
    {
        if (IsRoleExitConfirmationOpen && SelectedRole is null && IsRoleEditorOpen) CloseNewRole();
        else IsRoleExitConfirmationOpen = false;
    }

    private void CloseNewRole()
    {
        if (SelectedRole is not null) return;
        IsRoleExitConfirmationOpen = false;
        _roleWorkspace.Remember(null, CurrentRoleDraft, false);
        RestoreRoleDraft(null);
        IsRoleEditorOpen = IsRoleMembersOpen = false;
        RefreshRolePresentation();
    }

    [RelayCommand]
    private void BackToRoles()
    {
        if (SelectedRole is null)
        {
            RequestNewRoleExit();
            return;
        }
        RememberRoleDraft();
        IsRoleEditorOpen = IsRoleMembersOpen = false;
        RefreshRolePresentation();
    }

    [RelayCommand]
    private void UseDefaultRoleColor()
    {
        RoleColor = string.Empty;
    }

    [RelayCommand(CanExecute = nameof(CanDuplicateRole))]
    private void DuplicateRole(RoleDto? role)
    {
        if (role is null) return;
        RememberRoleDraft();
        var source = role.Id == SelectedRole?.Id
            ? new RoleEditorDraft(RoleName, RolePosition, DraftRolePermissions, RoleColor)
            : _roleWorkspace.Restore(role.Id) ??
              new RoleEditorDraft(role.Name, role.Position, role.Permissions, role.Color ?? "");
        var suffix = 2;
        var stem = source.Name.Length > 115 ? source.Name[..115] : source.Name;
        var name = stem + " (" + suffix + ")";
        while (Roles.Any(item => item.Name == name)) name = stem + " (" + ++suffix + ")";
        SelectedRole = null;
        _roleWorkspace.SetNew(new RoleEditorDraft(name, Roles.Count, source.Permissions, source.Color));
        RestoreRoleDraft(null);
        IsRoleMembersOpen = false;
        IsRoleEditorOpen = true;
    }

    private bool CanDuplicateRole(RoleDto? role)
    {
        return CanEdit && role is not null && CanEditRoleDefinition(role) &&
               _roleWorkspace.NewDraft is null &&
               !(SelectedRole is null && HasRoleDraftChanges);
    }

    internal int FindMovableRoleIndex(Guid roleId)
    {
        var index = 0;
        foreach (var role in Roles)
        {
            if (!CanEditRoleDefinition(role)) continue;
            if (role.Id == roleId) return index;
            index++;
        }

        return -1;
    }

    internal void MoveRoleByOffset(Guid roleId, int offset)
    {
        var index = FindMovableRoleIndex(roleId);
        if (index >= 0) MoveRole(roleId, index + offset);
    }

    internal void MoveRole(Guid roleId, int destination)
    {
        if (!CanEdit || Roles.FirstOrDefault(role => role.Id == roleId) is not { } source ||
            !CanEditRoleDefinition(source)) return;
        var slots = Roles.Where(role => role.Id != CreatorRoleId).ToArray();
        var ordered = RoleOrderEditor.Move(slots, roleId, destination, CanEditRoleDefinition);
        if (ordered is null) return;
        RememberRoleDraft();
        foreach (var (role, position) in ordered.Select((role, index) => (role, index + 1)))
        {
            if (!CanEditRoleDefinition(role)) continue;
            var draft = _roleWorkspace.Restore(role.Id) ??
                        new RoleEditorDraft(role.Name, role.Position, role.Permissions, role.Color ?? "");
            _roleWorkspace.Set(role.Id, draft with { Position = position });
            if (SelectedRole?.Id == role.Id) RolePosition = position;
        }

        RoleDto[] replacement = [.. Roles.Where(role => role.Id == CreatorRoleId), .. ordered];
        Roles.ReplaceWith(replacement);
        RefreshFormCommands(FormChanges.Roles);
    }

    private void RefreshRolePresentation()
    {
        var permissions = DraftRolePermissions;
        foreach (var permission in RolePermissions)
        {
            var prerequisitesMet =
                AdministrationEditingPolicy.AreRolePermissionPrerequisitesMet(permission.Permission, permissions);
            permission.CanEdit = prerequisitesMet &&
                                 (permission.Permission != ChannelPermission.ActOnAdministration ||
                                  CanGrantAdministrationActions);
            permission.UnavailableReason = prerequisitesMet ? null : permission.Permission switch
            {
                ChannelPermission.ActOnAdministration => TextValue.Resource("AdminRolePermissionRequiresModeration"),
                _ => TextValue.Resource("AdminRolePermissionRequires",
                    TextValue.Resource("Permission" + AdministrationEditingPolicy.GetRequiredRolePermission(permission.Permission)))
            };
        }

        foreach (var property in new[]
                 {
                     nameof(RoleRows), nameof(RoleListTitle),
                     nameof(CanEditRole), nameof(CanEditRoleName), nameof(CanDeleteRole)
                 })
            OnPropertyChanged(property);
        DuplicateRoleCommand.NotifyCanExecuteChanged();
    }

    private bool CanGrantAdministrationActions => Client.HasFullAccess;

    private bool CanEditRoleDefinition(RoleDto role)
    {
        var hasAdministrativeMembers = (_snapshot?.Users ?? []).Any(user => !user.IsCreator &&
            (role.Id == EveryoneRoleId || user.RoleIds.Contains(role.Id)) &&
            user.Permissions.HasFlag(ChannelPermission.OpenAdminPanel));
        return AdministrationEditingPolicy.CanEditRole(role.Id, role.Permissions, CanGrantAdministrationActions,
            Client.Permissions, hasAdministrativeMembers);
    }
}
