using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Profile;
using Rokat.Desktop.Services.Profiles;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Projects one authorized server participant row for the administration workspace.</summary>
public sealed partial class AdministrationParticipantItem(
    AdminParticipantDto source,
    AvatarImageItem avatar,
    bool canViewJoinSource) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProfileCopyFailed))]
    public partial TextValue ProfileCopyFeedback { get; internal set; } = string.Empty;

    public bool ProfileCopyFailed => ProfileCopyFeedback.ResourceKey == "UiCopyManually";

    [RelayCommand]
    private void DismissProfileCopyFeedback() => ProfileCopyFeedback = string.Empty;

    [ObservableProperty]
    public partial MemberRoleDto? Role { get; internal set; }

    public Guid ProfileId { get; } = source.UserId;
    public AvatarImageItem Avatar { get; } = avatar;
    public ProfileCropDto? AvatarCrop { get; } = source.AvatarCrop;
    public string DisplayName { get; } = source.DisplayName;
    public TextValue Initials => TextValue.Raw(DisplayNameInitials.FromDisplayName(DisplayName));
    public string UserId { get; } = source.UserId.ToString("D");
    public TextValue JoinedAt => source.JoinedAt is { } joinedAt
        ? TextValue.Date(joinedAt.ToLocalTime(), "DaySeparatorPattern")
        : TextValue.Resource("UiUnknown");
    public bool CanViewJoinSource { get; } = canViewJoinSource;
    public TextValue JoinSource => !CanViewJoinSource
        ? TextValue.Raw(string.Empty)
        : !source.JoinSourceKnown
            ? TextValue.Resource("UiUnknown")
            : source.JoinLinkId is { } linkId
                ? TextValue.Raw(linkId.ToString("D"))
                : TextValue.Resource("AdminParticipantsGeneralLink");
}
