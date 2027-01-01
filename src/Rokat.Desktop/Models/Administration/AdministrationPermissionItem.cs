using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Tracks one editable permission in a role draft without resolving localized text.</summary>
public sealed partial class AdministrationPermissionItem(ChannelPermission permission) : ObservableObject
{
    public ChannelPermission Permission { get; } = permission;
    public TextValue Name => TextValue.Resource("Permission" + Permission);
    public TextValue Description => TextValue.Resource("PermissionHelp" + Permission);
    public TextValue RoleName => Permission == ChannelPermission.ViewChannel
        ? TextValue.Resource("AdminRoleBaseChannelAccess") : Name;
    public TextValue RoleDescription => Permission == ChannelPermission.ViewChannel
        ? TextValue.Resource("AdminRoleBaseChannelAccessHelp") : Description;
    public bool IsBaseChannelAccess => Permission == ChannelPermission.ViewChannel;

    internal string GroupNameKey => Permission switch
    {
        ChannelPermission.ViewChannel or ChannelPermission.ManageChannels => "UiChannels",
        ChannelPermission.ManageMessages or ChannelPermission.UseMarkdown or ChannelPermission.AttachFiles or
            ChannelPermission.AddReactions or ChannelPermission.SendVoiceMessages or ChannelPermission.CreatePolls or
            ChannelPermission.ManagePolls or ChannelPermission.ManagePinnedMessages => "UiMessages",
        ChannelPermission.ModerateVoice or ChannelPermission.StartStreams or ChannelPermission.MuteMembers or
            ChannelPermission.MoveMembers or ChannelPermission.CreateTemporaryRooms => "UiVoiceAndVideo",
        ChannelPermission.UseFileStorage or ChannelPermission.ManageFileStorage => "UiFiles",
        ChannelPermission.KickMembers or ChannelPermission.RemoveMembers or ChannelPermission.BanMembers or
            ChannelPermission.ModerateMembers or
            ChannelPermission.ActOnAdministration => "AdminPermissionGroupMembers",
        _ => "AdminPermissionGroupServer"
    };

    [ObservableProperty] public partial bool Allowed { get; set; }
    [ObservableProperty] public partial bool CanEdit { get; set; } = true;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnavailableReason))]
    public partial TextValue? UnavailableReason { get; set; }

    public bool HasUnavailableReason => UnavailableReason is not null;
}
