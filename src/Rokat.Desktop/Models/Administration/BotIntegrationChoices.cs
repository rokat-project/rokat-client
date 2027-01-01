using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Presents a capability with its data access explanation and explicit consent state.</summary>
public sealed class BotPermissionChoice(string permission, bool required, bool selected) : ObservableObject
{
    public string Permission { get; } = permission;
    public bool Required { get; } = required;
    public bool CanChange => !Required;
    public TextValue Title => TextValue.Resource(TitleKey(Permission));
    public TextValue Description => TextValue.Resource(Permission == BotPermissions.PinsManage
        ? "PermissionHelpManagePinnedMessages"
        : "BotPermissionHelp" + Permission.Replace(".", string.Empty));

    internal static string TitleKey(string permission) => permission switch
    {
        BotPermissions.MessagesSend => "PermissionSendMessages",
        BotPermissions.PollsCreate => "PermissionCreatePolls",
        BotPermissions.PollsManage => "PermissionManagePolls",
        BotPermissions.MembersKick => "PermissionKickMembers",
        BotPermissions.MembersBan => "PermissionBanMembers",
        _ => "BotPermission" + permission.Replace(".", string.Empty)
    };

    public bool Selected
    {
        get;
        set => SetProperty(ref field, Required || value);
    } = required || selected;
}

/// <summary>Keeps channel consent separate from the administrator's ordinary channel list.</summary>
public sealed partial class BotChannelChoice(Guid id, string name, bool selected) : ObservableObject
{
    [ObservableProperty] public partial bool Selected { get; set; } = selected;
    public Guid Id { get; } = id;
    public string Name { get; } = name;
}

/// <summary>Shows a stable installation identity alongside locally editable naming and external origin.</summary>
public sealed class BotIntegrationItem(BotInstallationDto source)
{
    public BotInstallationDto Source { get; } = source;
    public Guid Id => Source.Id;
    public string DisplayName => Source.DisplayName;
    public string Namespace => "/" + Source.CommandNamespace;
    public string Origin => Source.ApplicationOrigin;

    /// <summary>Identifies a proposal requiring additional mandatory permissions.</summary>
    public static bool RequiresApproval(BotInstallationDto source) =>
        source.ProposedManifest is { } proposed &&
        proposed.RequiredPermissions.Except(source.Permissions).Any();

    public bool NeedsApproval => RequiresApproval(Source);

    public bool IsDisabled => Source.State == "Disabled";

    public TextValue Status => TextValue.Resource(IsDisabled ? "BotDisabled" :
        Source.IsOnline ? "UiOnline" : "UiOffline");
}
