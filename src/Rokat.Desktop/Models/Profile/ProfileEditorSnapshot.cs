using Rokat.Client.Core.Transport;

namespace Rokat.Desktop.Models.Profile;

public sealed record ProfileEditorSnapshot(
    string DisplayName,
    string AboutMe,
    string CustomStatus,
    string AccentColor,
    ProfileAvatarContent? Avatar,
    ProfileAvatarContent? Banner,
    ProfileCropDto AvatarCrop,
    ProfileCropDto BannerCrop,
    IReadOnlyList<ProfileLinkDto> Links,
    bool HideGameActivity,
    bool DisableProfileAnimations,
    IReadOnlyList<ManualGameMappingSnapshot>? ManualGames = null,
    PresenceStatus SelectedPresence = PresenceStatus.Online);
