using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Client.Core.Administration;
using Rokat.Desktop.Infrastructure.Collections;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Edits role definitions and reads assignments, bans and the administrator audit trail.</summary>
public sealed partial class AdministrationViewModel
{
    private static readonly Guid EveryoneRoleId = BuiltInRoleIds.Everyone;
    private static readonly Guid CreatorRoleId = BuiltInRoleIds.Creator;

    private static bool IsProtectedRole(Guid roleId)
    {
        return AdministrationEditingPolicy.IsProtectedRole(roleId);
    }

    private readonly RoleDraftWorkspace _roleWorkspace = new();
    private bool _suppressRoleDraftCache;
    private RoleDto? _rolePendingDeletion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEditRole), nameof(CanEditRoleName), nameof(CanDeleteRole))]
    [NotifyPropertyChangedFor(nameof(MembersRole), nameof(RoleMembers), nameof(HasRoleMembers))]
    public partial RoleDto? SelectedRole { get; set; }

    [ObservableProperty] public partial string RoleName { get; set; } = string.Empty;
    [ObservableProperty] public partial string RoleColor { get; set; } = string.Empty;
    [ObservableProperty] public partial decimal RolePosition { get; set; }

    [ObservableProperty] public partial bool IsDeleteRoleConfirmationVisible { get; private set; }

    public ObservableCollection<RoleDto> Roles { get; } = [];
    public ObservableCollection<AdministrationPermissionItem> RolePermissions { get; } = [];
    public IReadOnlyList<AdministrationPermissionGroup> RolePermissionGroups { get; } = [];
    public bool CanEditRole => SelectedRole is null || CanEditRoleDefinition(SelectedRole);
    public bool CanEditRoleName => CanEditRole || (SelectedRole?.Id == CreatorRoleId && Client.HasFullAccess);
    public bool CanDeleteRole => SelectedRole is { } role && !IsProtectedRole(role.Id) && CanEditRole;

    public bool CanSaveRole => CanEdit && CanEditRoleName && CurrentRoleDraft.IsValid && HasRoleDraftChanges;

    public TextValue RoleEditorTitle =>
        SelectedRole is { } role
            ? TextValue.Raw(string.IsNullOrWhiteSpace(RoleName) ? role.Name : RoleName.Trim())
            : TextValue.Resource("AdminFormsUxNewRole");

    public bool HasRoleDrafts => UnsavedRoleDraftCount > 0;

    public bool ShowRoleEditorHint => RoleEditorHintKey is not null;
    public TextValue RoleDraftHint =>
        RoleEditorHintKey is { } key ? TextValue.Resource(key) : TextValue.Raw(string.Empty);
    public bool RoleNameRequired => CanEditRoleName && string.IsNullOrWhiteSpace(RoleName);
    public bool HasInvalidRoleColor => CanEditRole && !IsRoleColorValid(RoleColor);

    private string? RoleEditorHintKey => SelectedRole switch
    {
        { Id: var id } when id == CreatorRoleId => "AdminCreatorRoleDescription",
        _ when !CanEditRole => "AdminRoleProtected",
        { Id: var id } when id == EveryoneRoleId => "AdminFormsUxSystemRole",
        _ => null
    };

    public TextValue DeleteRoleConfirmation =>
        TextValue.Resource("AdminFormsUxDeleteRoleConfirm", _rolePendingDeletion?.Name ?? string.Empty);

    private ChannelPermission DraftRolePermissions => RolePermissions.Where(item => item.Allowed)
        .Aggregate((SelectedRole?.Permissions ?? _roleWorkspace.NewDraft?.Permissions ?? ChannelPermission.None) &
                   ChannelPermissionCatalog.ChannelOnlyPermissions,
            (current, item) => current | item.Permission);

    private RoleEditorDraft CurrentRoleDraft => SelectedRole is { } role && role.Id == CreatorRoleId
        ? new RoleEditorDraft(RoleName, role.Position, role.Permissions, role.Color ?? string.Empty)
        : new RoleEditorDraft(RoleName, RolePosition, DraftRolePermissions, RoleColor);

    private bool HasRoleDraftChanges => SelectedRole is { } selected
        ? (CanEditRoleName && RoleName.Trim() != selected.Name) ||
          (CanEditRole && (RolePosition != selected.Position || DraftRolePermissions != selected.Permissions ||
                           RoleColor != (selected.Color ?? string.Empty)))
        : !string.IsNullOrWhiteSpace(RoleName) || RolePosition != Roles.Count ||
          DraftRolePermissions != ChannelPermission.None || RoleColor.Length > 0;

    private int UnsavedRoleDraftCount => (HasRoleDraftChanges ? 1 : 0) +
                                         _roleWorkspace.Drafts.Count(draft => draft.Key != SelectedRole?.Id) +
                                         (SelectedRole is not null && _roleWorkspace.NewDraft is not null ? 1 : 0);

    protected override void OnPropertyChanging(PropertyChangingEventArgs e)
    {
        if (e.PropertyName == nameof(SelectedRole) && !_suppressRoleDraftCache) RememberRoleDraft();
        base.OnPropertyChanging(e);
    }

    partial void OnSelectedRoleChanged(RoleDto? value)
    {
        IsRoleExitConfirmationOpen = false;
        UpdateFormDrafts(() =>
        {
            CancelDeleteRole();
            OnPropertyChanged(nameof(RoleMembersTitle));
            RestoreRoleDraft(value);
            RefreshFormCommands(FormChanges.Roles);
            OnPropertyChanged(nameof(RoleRows));
        });
    }

    private void OnRolePermissionChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(AdministrationPermissionItem.Allowed))
            RefreshFormCommands(FormChanges.Roles);
    }

    private void RememberRoleDraft()
    {
        _roleWorkspace.Remember(SelectedRole?.Id, CurrentRoleDraft, HasRoleDraftChanges);
    }

    private void RestoreRoleDraft(RoleDto? role)
    {
        UpdateFormDrafts(() =>
        {
            var draft = _roleWorkspace.Restore(role?.Id);
            RoleName = draft?.Name ?? role?.Name ?? string.Empty;
            RolePosition = draft?.Position ?? role?.Position ?? Roles.Count;
            RoleColor = draft?.Color ?? role?.Color ?? string.Empty;
            var permissions = draft?.Permissions ?? role?.Permissions ?? ChannelPermission.None;
            foreach (var permission in RolePermissions) permission.Allowed = permissions.HasFlag(permission.Permission);
            RefreshFormCommands(FormChanges.Roles);
        });
    }

    private async Task LoadRolesAsync(bool resetDrafts = true)
    {
        await LoadSnapshotAsync();
        var selectedId = SelectedRole?.Id;
        var roles = await Client.ExecuteAsync((api, address, token, ct) => api.GetAdminRolesAsync(address, token, ct),
            _lifetime.Token);
        if (_lifetime.IsCancellationRequested || !CanManageRoles) return;
        UpdateFormDrafts(() =>
        {
            _suppressRoleDraftCache = true;
            try
            {
                if (resetDrafts)
                {
                    _roleWorkspace.Clear();
                }

                Roles.ReplaceWith(roles.OrderBy(role => role.Position).ThenBy(role => role.Name, StringComparer.CurrentCulture));
                RoleCount = Roles.Count;
                SelectedRole = Roles.FirstOrDefault(role => role.Id == selectedId) ?? Roles.FirstOrDefault();
                if (IsRoleMembersOpen && SelectedRole?.Id != selectedId)
                {
                    RoleMemberSearch = string.Empty;
                    IsRoleMembersOpen = false;
                    IsRoleEditorOpen = SelectedRole is not null;
                }
                RestoreRoleDraft(SelectedRole);
            }
            finally
            {
                _suppressRoleDraftCache = false;
            }

            RefreshFormCommands(FormChanges.Roles);
        });
    }

    [RelayCommand]
    private void NewRole()
    {
        IsRoleEditorOpen = true;
        IsRoleMembersOpen = false;
        CancelDeleteRole();
        if (SelectedRole is null) return;
        SelectedRole = null;
    }

    private async Task SaveRoleDraftAsync(Guid? id, RoleEditorDraft draft)
    {
        if (!draft.IsValid) throw new ArgumentException("Invalid role draft.", nameof(draft));
        var selected = id is { } roleId ? Roles.First(role => role.Id == roleId) : null;
        var color = string.IsNullOrWhiteSpace(draft.Color) ? null : draft.Color;
        RoleDto result;
        if (selected is not null)
            result = await Client.ExecuteAsync((api, address, token, ct) => api.UpdateAdminRoleAsync(address, token,
                new UpdateRoleRequest(Guid.NewGuid(), selected.Id, draft.Name.Trim(), draft.Permissions,
                    selected.Version,
                    checked((int)draft.Position), color), ct), _lifetime.Token);
        else
            result = await Client.ExecuteAsync((api, address, token, ct) => api.CreateAdminRoleAsync(address, token,
                    new CreateRoleRequest(Guid.NewGuid(), draft.Name.Trim(), draft.Permissions,
                        checked((int)draft.Position), color),
                    ct),
                _lifetime.Token);
        UpdateFormDrafts(() =>
        {
            var editingSavedRole = id is null ? SelectedRole is null : SelectedRole?.Id == id;
            var current = CurrentRoleDraft;
            RememberRoleDraft();
            _roleWorkspace.Accept(id, result.Id, draft, editingSavedRole, current);
            Roles.ReplaceWith(
                (RoleDto[])[.. Roles.Where(role => role.Id != result.Id).Append(result).OrderBy(role => role.Position)
                    .ThenBy(role => role.Name, StringComparer.CurrentCulture)]);
            if (editingSavedRole)
            {
                _suppressRoleDraftCache = true;
                try
                {
                    if (SelectedRole == result) RestoreRoleDraft(result);
                    else SelectedRole = result;
                }
                finally
                {
                    _suppressRoleDraftCache = false;
                }
            }

            RoleCount = Roles.Count;
            SetFormSaved(id is null ? "AdminFormsUxRoleCreated" : "AdminFormsUxRoleSaved", FormChanges.Roles);
        });
    }

    [RelayCommand]
    private void RequestDeleteRole()
    {
        if (SelectedRole is not { } selected || !CanDeleteRole) return;
        _rolePendingDeletion = selected;
        OnPropertyChanged(nameof(DeleteRoleConfirmation));
        IsDeleteRoleConfirmationVisible = true;
    }

    [RelayCommand]
    private void CancelDeleteRole()
    {
        IsDeleteRoleConfirmationVisible = false;
        _rolePendingDeletion = null;
    }

    [RelayCommand]
    private Task ConfirmDeleteRoleAsync()
    {
        return RunAsync(async () =>
        {
            if (_rolePendingDeletion is not { } selected || IsProtectedRole(selected.Id)) return;
            await Client.ExecuteAsync((api, address, token, ct) => api.DeleteAdminRoleAsync(address, token,
                new DeleteRoleRequest(Guid.NewGuid(), selected.Id, selected.Version), ct), _lifetime.Token);
            CancelDeleteRole();
            _roleWorkspace.Remove(selected.Id);
            await LoadRolesAsync(false);
            SetFormSaved("AdminAuditRoleDeleted");
        });
    }

    private async Task LoadBansAsync(bool refreshAudit = false)
    {
        var panel = GetBansPanel();
        if (panel is null || _disposed || _lifetime.IsCancellationRequested || !Client.CanOpenSection("bans")) return;
        var lifetimeToken = _lifetime.Token;
        var bans = await Client.ExecuteAsync((api, address, accessToken, ct) =>
            api.GetAdminBansAsync(address, accessToken, ct), lifetimeToken);
        if (_disposed || lifetimeToken.IsCancellationRequested || !Client.CanOpenSection("bans")) return;
        if ((refreshAudit && CanViewAudit) || bans.Any(ban => ban.DisplayName is null && ban.UserId.HasValue))
        {
            await LoadSnapshotAsync();
            if (_disposed || lifetimeToken.IsCancellationRequested || !Client.CanOpenSection("bans")) return;
        }
        var items = bans.OrderByDescending(ban => ban.IsActive).Select(ban =>
            new AdministrationBanItem(ban, ban.DisplayName ?? UserName(ban.UserId), () => RunAsync(async () =>
            {
                await Client.ExecuteAsync((api, address, token, ct) => api.RevokeAdminBanAsync(address, token,
                    ban.Id, new RevokeBanRequest(Guid.NewGuid()), ct), _lifetime.Token);
                await LoadBansAsync(refreshAudit: true);
                SetFormSaved("AdminAuditBanRevoked");
            }))).ToArray();
        if (Client.CanOpenSection("bans")) panel.SetItems(items);
    }

    private string UserName(Guid? id)
    {
        return _snapshot?.Users.FirstOrDefault(user => user.Id == id)?.DisplayName ??
               id?.ToString() ?? string.Empty;
    }

    private string TargetName(Guid? id)
    {
        return _snapshot?.Channels.FirstOrDefault(channel => channel.Id == id)?.Name ??
               Roles.FirstOrDefault(role => role.Id == id)?.Name ?? UserName(id);
    }
}
