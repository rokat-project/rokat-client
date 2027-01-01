using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Represents one human-readable permission overwrite choice.</summary>
public sealed partial class ChannelPermissionRule(ChannelPermission permission) : ObservableObject
{
    public ChannelPermission Permission { get; } = permission;
    public TextValue Name => TextValue.Resource("Permission" + Permission);
    public TextValue Description => TextValue.Resource("ChannelRuleHelp" + Permission);
    public bool IsDenied => Mode == PermissionRuleMode.Deny;
    public bool IsInherited => Mode == PermissionRuleMode.Inherit;
    public bool IsAllowed => Mode == PermissionRuleMode.Allow;

    [RelayCommand]
    private void Deny()
    {
        Mode = PermissionRuleMode.Deny;
    }

    [RelayCommand]
    private void Inherit()
    {
        Mode = PermissionRuleMode.Inherit;
    }

    [RelayCommand]
    private void Allow()
    {
        Mode = PermissionRuleMode.Allow;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDenied), nameof(IsInherited), nameof(IsAllowed))]
    public partial PermissionRuleMode Mode { get; set; }
}
