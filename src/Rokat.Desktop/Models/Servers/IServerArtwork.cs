using Avalonia.Media.Imaging;
using Rokat.Client.Core.Transport;

namespace Rokat.Desktop.Models.Servers;

/// <summary>Provides the artwork rendered by the server information header.</summary>
public interface IServerArtwork
{
    Bitmap? Banner { get; }
    ProfileAvatarContent? BannerContent => null;
    ProfileCropDto? BannerCrop => null;
    ProfileAvatarContent? CoverContent { get; }
    ProfileCropDto? CoverCrop { get; }
    string? CoverColor { get; }
    bool HasBanner { get; }
    bool HasCover { get; }
    bool HasSolidCover { get; }
    bool ShowCoverFrame { get; }
    bool ShowDefaultCoverDots { get; }
    bool IsBannerLoading { get; }
    bool IsCoverLoading { get; }
}
