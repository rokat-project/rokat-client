namespace Rokat.Client.Core.Transport;

/// <summary>Reads and partially changes the authenticated profile and retrieves visible avatars from its own server.</summary>
public interface IProfileApi
{
    Task<ProfileDto> GetProfileAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default);

    Task<ProfileDto> UpdateProfileAsync(Uri serverAddress, string accessToken, ProfileUpdate update,
        CancellationToken cancellationToken = default);

    Task<ProfileAvatarContent?> GetAvatarAsync(Uri serverAddress, string accessToken, Guid userId, long version,
        CancellationToken cancellationToken = default);

    Task<ProfileAvatarContent?> GetBannerAsync(Uri serverAddress, string accessToken, Guid userId, long version,
        CancellationToken cancellationToken = default);

    Task<MemberCardDto> GetMemberCardAsync(Uri serverAddress, string accessToken, Guid userId,
        CancellationToken cancellationToken = default);
}

public sealed record ProfileAvatarContent(string ContentType, byte[] Bytes);

public sealed record ProfileUpdate(
    Guid RequestId,
    string? DisplayName = null,
    ProfileAvatarContent? Avatar = null,
    bool RemoveAvatar = false,
    ProfileAvatarContent? Banner = null,
    bool RemoveBanner = false,
    string? AboutMe = null,
    string? CustomStatus = null,
    string? AccentColor = null,
    IReadOnlyList<ProfileLinkDto>? Links = null,
    ProfileCropDto? AvatarCrop = null,
    ProfileCropDto? BannerCrop = null,
    long? ExpectedProfileVersion = null)
{
    public bool HasChanges => DisplayName is not null || Avatar is not null || RemoveAvatar || Banner is not null ||
                              RemoveBanner ||
                              AboutMe is not null || CustomStatus is not null || AccentColor is not null ||
                              Links is not null || AvatarCrop is not null || BannerCrop is not null;
}
