using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Infrastructure.Appearance;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Profile;
using Rokat.Desktop.Services.Profiles;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Presents a server-ordered member group with localized online and offline headings.</summary>
public sealed class MemberGroupItem : ObservableObject
{
    private readonly string? _roleName;
    private readonly int _position;
    private readonly bool _offline;

    internal MemberGroupItem(MemberGroupDto source, ProfileSession? profile, MemberGroupItem? previous)
    {
        Key = GetKey(source);
        _roleName = source.RoleName;
        _position = source.Position;
        _offline = IsOffline(source);
        var previousMembers = new Dictionary<Guid, MemberCardItem>(previous?.Members.Count ?? 0);
        if (previous is not null)
            foreach (var member in previous.Members)
                previousMembers.TryAdd(member.UserId, member);

        var members = new MemberCardItem[source.Members.Count];
        for (var index = 0; index < members.Length; index++)
        {
            var member = source.Members[index];
            members[index] = previousMembers.Remove(member.UserId, out var prior) && prior.Matches(member)
                ? prior
                : new MemberCardItem(member, profile, source.RoleId);
        }

        Members = members;
    }

    internal (Guid? RoleId, bool Offline) Key { get; }

    internal static (Guid? RoleId, bool Offline) GetKey(MemberGroupDto group)
    {
        return (group.RoleId, group.RoleId is null && IsOffline(group));
    }

    private static bool IsOffline(MemberGroupDto group)
    {
        return group.Members.Count > 0 && !group.Members[0].IsOnline;
    }

    public TextValue DisplayName => _roleName ?? TextValue.Resource(_offline ? "UiOffline" : "UiOnline");

    public IReadOnlyList<MemberCardItem> Members { get; }

    internal bool Matches(MemberGroupDto other)
    {
        var count = Members.Count;
        var unchanged = Key == GetKey(other) && _roleName == other.RoleName && _position == other.Position &&
                        count == other.Members.Count;
        for (var index = 0; unchanged && index < count; index++)
            unchanged = Members[index].Matches(other.Members[index]);
        return unchanged;
    }
}

/// <summary>Presents a member's status and role badges without repeating the directory group heading.</summary>
public sealed class MemberCardItem(MemberCardDto source, ProfileSession? profile = null, Guid? groupRoleId = null)
    : ObservableObject
{
    internal bool Matches(MemberCardDto other)
    {
        return source.UserId == other.UserId && source.DisplayName == other.DisplayName &&
               source.AvatarUrl == other.AvatarUrl && source.AvatarCrop == other.AvatarCrop &&
               source.IsOnline == other.IsOnline && source.Presence == other.Presence &&
               source.IsBot == other.IsBot &&
               source.ActivityText == other.ActivityText &&
               source.AvatarVersion == other.AvatarVersion && source.ProfileVersion == other.ProfileVersion &&
               source.AccentColor == other.AccentColor && source.BannerVersion == other.BannerVersion &&
               source.GameActivity == other.GameActivity && source.CustomStatus == other.CustomStatus &&
               source.Roles.SequenceEqual(other.Roles);
    }

    public AvatarImageItem Avatar { get; } =
        profile?.GetAvatar(source.UserId) ?? new AvatarImageItem(source.AccentColor, source.ProfileVersion);

    public Guid UserId => source.UserId;
    public MemberCardDto Source => source;
    public string DisplayName => source.DisplayName;
    public bool IsBot => source.IsBot;

    public RoleNicknameAppearance Nickname { get; } = profile?.GetNickname(source.UserId) ??
        new RoleNicknameAppearance
        { Color = RoleNicknameAppearance.Resolve(source.Roles) };

    public string Initials => DisplayNameInitials.FromDisplayName(DisplayName);

    public IReadOnlyList<MemberRoleDto> Roles { get; } =
        (MemberRoleDto[])[.. source.Roles.Where(role => role.Id != BuiltInRoleIds.Everyone)];

    public IReadOnlyList<MemberRoleDto> RoleBadges { get; } =
        [.. source.Roles.Where(role => role.Id != BuiltInRoleIds.Everyone && role.Id != groupRoleId)];

    public bool HasRoleBadges => RoleBadges.Count > 0;

    public string SecondaryText => source.ActivityText ?? string.Empty;

    public bool HasSecondaryText => !string.IsNullOrWhiteSpace(SecondaryText);
    public string? GameName => source.GameActivity?.Name;
    public string? GameId => source.GameActivity?.GameId;
    public bool HasGameActivity => source is { IsOnline: true, GameActivity: not null };
    public Avalonia.Media.IBrush PresenceBrush => PresencePresentation.Brush(source.Presence);
    public TextValue StatusText => PresencePresentation.Text(source.Presence);
}
