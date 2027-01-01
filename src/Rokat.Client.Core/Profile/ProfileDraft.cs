using System.Text.Json;

namespace Rokat.Client.Core.Profile;

public enum ProfileDraftFailure
{
    Name,
    Text,
    Color,
    Links,
    Crop
}

/// <summary>Identifies a rejected local profile draft without depending on UI localization.</summary>
public sealed class ProfileDraftException(ProfileDraftFailure failure)
    : ArgumentException("The profile draft is invalid.")
{
    public ProfileDraftFailure Failure { get; } = failure;
}

/// <summary>Creates a complete, immutable profile value after validating text, links and image crops.</summary>
public sealed record ProfileDraft
{
    private static readonly System.Buffers.SearchValues<char> HexDigits = System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");
    public ProfileDraft(string displayName, string aboutMe, string customStatus, string accentColor,
        IEnumerable<ProfileLinkDto> links, ProfileCropDto avatarCrop, ProfileCropDto bannerCrop)
    {
        ValidateText(displayName, aboutMe, customStatus);
        if (accentColor is not ({ Length: 7 } and ['#', ..]) ||
            accentColor.AsSpan(1).ContainsAnyExcept(HexDigits))
            throw new ProfileDraftException(ProfileDraftFailure.Color);
        var normalizedLinks = NormalizeLinks(links);
        if (!AreLinksValid(normalizedLinks)) throw new ProfileDraftException(ProfileDraftFailure.Links);
        RequireCrop(avatarCrop);
        RequireCrop(bannerCrop);

        DisplayName = displayName.Trim();
        AboutMe = aboutMe.Trim();
        CustomStatus = customStatus.Trim();
        AccentColor = accentColor.ToUpperInvariant();
        Links = Array.AsReadOnly(normalizedLinks);
        AvatarCrop = avatarCrop;
        BannerCrop = bannerCrop;
    }

    /// <summary>Validates profile text and links without changing their values.</summary>
    public static void ValidateTextAndLinks(string displayName, string aboutMe, string customStatus,
        ProfileLinkDto[] links)
    {
        ValidateText(displayName, aboutMe, customStatus);
        if (!AreLinksValid(links)) throw new ProfileDraftException(ProfileDraftFailure.Links);
    }

    private static void ValidateText(string displayName, string aboutMe, string customStatus)
    {
        if (string.IsNullOrWhiteSpace(displayName) || displayName.Trim().Length > 128)
            throw new ProfileDraftException(ProfileDraftFailure.Name);
        if (aboutMe.Length > ProfileConstants.MaximumAboutMeLength ||
            customStatus.Length > ProfileConstants.MaximumStatusLength)
            throw new ProfileDraftException(ProfileDraftFailure.Text);
    }

    /// <summary>Checks whether the current links can be kept in the draft while another row is opened.</summary>
    public static bool CanAppendLink(IEnumerable<ProfileLinkDto> links)
    {
        var normalized = NormalizeLinks(links);
        return normalized.Length < ProfileConstants.MaximumLinks && AreLinksValid(normalized);
    }

    private static ProfileLinkDto[] NormalizeLinks(IEnumerable<ProfileLinkDto> links) =>
        links.Select(link => new ProfileLinkDto(link.Label.Trim(), link.Url.Trim())).ToArray();

    private static bool AreLinksValid(ProfileLinkDto[] links) =>
        links.Length <= ProfileConstants.MaximumLinks &&
        links.All(link => IsValidLinkLabel(link.Label) && IsValidLinkUrl(link.Url)) &&
        JsonSerializer.Serialize(links, ProfileDraftJsonContext.Default.ProfileLinkDtoArray).Length <=
        ProfileConstants.MaximumLinksJsonLength;

    /// <summary>Checks a normalized label against the profile link rules.</summary>
    public static bool IsValidLinkLabel(string label) =>
        !string.IsNullOrWhiteSpace(label) &&
        label.Length <= ProfileConstants.MaximumLinkLabelLength &&
        !label.Any(char.IsControl);

    /// <summary>Checks a normalized address independently of the other fields in a link row.</summary>
    public static bool IsValidLinkUrl(string url) => TryGetLinkAddress(url, out _);

    /// <summary>Checks the literal HTTP(S) authority before allowing Uri to normalize the address.</summary>
    public static bool TryGetLinkAddress(string? url, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? address)
    {
        address = null;
        if (string.IsNullOrEmpty(url) || url.Length > ProfileConstants.MaximumLinkUrlLength || url.Any(char.IsControl)) return false;
        // Uri accepts "https://https://host" by interpreting "https:" as the host with an empty port.
        // Check only the authority; another URL in a valid path or query is not a duplicate scheme.
        var start = url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 8 :
            url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 7 : 0;
        if (start == 0) return false;
        var authority = url.AsSpan(start);
        var end = authority.IndexOfAny('/', '?', '#');
        if (end >= 0) authority = authority[..end];
        if (authority.IsEmpty || authority[^1] == ':') return false;
        foreach (var character in authority)
            if (char.IsWhiteSpace(character) || character is '\\' or '@') return false;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) ||
            parsed.Scheme is not ("http" or "https") || string.IsNullOrWhiteSpace(parsed.Host) ||
            !string.IsNullOrEmpty(parsed.UserInfo)) return false;
        address = parsed;
        return true;
    }

    public string DisplayName { get; }
    public string AboutMe { get; }
    public string CustomStatus { get; }
    public string AccentColor { get; }
    public IReadOnlyList<ProfileLinkDto> Links { get; }
    public ProfileCropDto AvatarCrop { get; }
    public ProfileCropDto BannerCrop { get; }

    public bool Equals(ProfileDraft? other)
    {
        return other is not null &&
               DisplayName == other.DisplayName && AboutMe == other.AboutMe && CustomStatus == other.CustomStatus &&
               AccentColor == other.AccentColor && AvatarCrop == other.AvatarCrop && BannerCrop == other.BannerCrop &&
               Links.SequenceEqual(other.Links);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(DisplayName);
        hash.Add(AboutMe);
        hash.Add(CustomStatus);
        hash.Add(AccentColor);
        hash.Add(AvatarCrop);
        hash.Add(BannerCrop);
        foreach (var link in Links) hash.Add(link);
        return hash.ToHashCode();
    }

    private static void RequireCrop(ProfileCropDto crop)
    {
        if (!double.IsFinite(crop.X) || !double.IsFinite(crop.Y) || !double.IsFinite(crop.Scale) ||
            crop.X is < 0 or > 1 || crop.Y is < 0 or > 1 || crop.Scale is < 1 or > 8)
            throw new ProfileDraftException(ProfileDraftFailure.Crop);
    }
}

/// <summary>Provides reflection-free metadata for profile link size validation.</summary>
[System.Text.Json.Serialization.JsonSerializable(typeof(ProfileLinkDto[]))]
internal sealed partial class ProfileDraftJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
