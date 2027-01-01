using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Groups role permissions under a localized heading.</summary>
public sealed partial class AdministrationPermissionGroup : ObservableObject
{
    public string NameKey { get; }
    private bool _expandedBeforeSearch;

    public AdministrationPermissionGroup(string nameKey, IReadOnlyList<AdministrationPermissionItem> permissions)
    {
        NameKey = nameKey;
        Permissions = permissions;
        FilteredPermissions = permissions;
        foreach (var permission in permissions)
            permission.PropertyChanged += OnPermissionPropertyChanged;
    }

    public TextValue Name => TextValue.Resource(NameKey);
    public IReadOnlyList<AdministrationPermissionItem> Permissions { get; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasVisiblePermissions))]
    public partial IReadOnlyList<AdministrationPermissionItem> FilteredPermissions { get; private set; }

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    public int EnabledCount => Permissions.Count(permission => permission.Allowed);
    public TextValue EnabledSummary => TextValue.Resource("UiCountOfTotal", EnabledCount, Permissions.Count);
    public bool HasVisiblePermissions => FilteredPermissions.Count > 0;

    [ObservableProperty]
    public partial string? FilterText { get; set; }

    partial void OnFilterTextChanged(string? oldValue, string? newValue)
    {
        if (string.IsNullOrWhiteSpace(oldValue)) _expandedBeforeSearch = IsExpanded;
        RefreshPermissions();
        if (string.IsNullOrWhiteSpace(newValue)) IsExpanded = _expandedBeforeSearch;
    }

    private void OnPermissionPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(AdministrationPermissionItem.Allowed)) return;

        OnPropertyChanged(nameof(EnabledCount));
        OnPropertyChanged(nameof(EnabledSummary));
    }

    internal void RefreshPermissions()
    {
        if (string.IsNullOrWhiteSpace(FilterText))
        {
            FilteredPermissions = Permissions;
            return;
        }

        var terms = FilterText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var localization = LocalizationService.Current;
        const CompareOptions options = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
        FilteredPermissions = (AdministrationPermissionItem[])[.. Permissions.Where(permission =>
        {
            var name = localization.Render(permission.RoleName);
            var description = localization.Render(permission.RoleDescription);
            var originalName = localization.Render(permission.Name);
            return terms.All(term => localization.Culture.CompareInfo.IndexOf(name, term, options) >= 0 ||
                                     localization.Culture.CompareInfo.IndexOf(description, term, options) >= 0 ||
                                     localization.Culture.CompareInfo.IndexOf(originalName, term, options) >= 0);
        })];
        IsExpanded = HasVisiblePermissions;
    }
}
