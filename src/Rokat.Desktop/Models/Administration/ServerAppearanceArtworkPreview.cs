using Avalonia.Media.Imaging;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Models.Servers;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Projects the current appearance draft into the same artwork inputs used by published server information.</summary>
public sealed record ServerAppearanceArtworkPreview(Bitmap? Banner, ProfileCropDto? BannerCrop,
    ProfileAvatarContent? CoverContent, ProfileCropDto? CoverCrop, string? CoverColor,
    bool IsBannerLoading, bool IsCoverLoading, bool ShowDefaultCoverDots) : IServerArtwork
{
    public ProfileAvatarContent? BannerContent { get; init; }
    public static ServerAppearanceArtworkPreview Empty { get; } = new(null, null, null, null, null, false, false, true);

    public bool HasBanner => Banner is not null || BannerContent is not null;
    public bool HasCover => CoverContent is not null;
    public bool HasSolidCover => !HasCover && CoverColor is not null;
    public bool HasCoverBackground => HasCover || HasSolidCover;
    public bool ShowCoverFrame => HasCoverBackground || IsCoverLoading;
}
