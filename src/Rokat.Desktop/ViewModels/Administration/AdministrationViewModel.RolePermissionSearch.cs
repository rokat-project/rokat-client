using CommunityToolkit.Mvvm.ComponentModel;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Filters the role permission catalog while preserving the original permission items.</summary>
public sealed partial class AdministrationViewModel
{
    public bool HasRolePermissionMatches => RolePermissionGroups.Any(group => group.HasVisiblePermissions);

    [ObservableProperty]
    public partial string? RolePermissionSearch { get; set; }

    partial void OnRolePermissionSearchChanged(string? value)
    {
        foreach (var group in RolePermissionGroups)
            group.FilterText = value;
        OnPropertyChanged(nameof(HasRolePermissionMatches));
    }

    internal void RefreshRolePermissionSearch()
    {
        if (string.IsNullOrWhiteSpace(RolePermissionSearch)) return;
        foreach (var group in RolePermissionGroups) group.RefreshPermissions();
        OnPropertyChanged(nameof(HasRolePermissionMatches));
    }
}
