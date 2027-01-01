using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Models.Profile;
using Rokat.Desktop.Services.Profiles;

namespace Rokat.Desktop.Models.Chat;

/// <summary>Presents an actual topic participant using the shared avatar cache and an initials fallback.</summary>
public sealed class ForumParticipantItem(ForumParticipantDto source, ProfileSession? profile = null) : ObservableObject
{
    public string DisplayName => source.DisplayName;
    public string Initials => DisplayNameInitials.FromDisplayName(DisplayName);

    public AvatarImageItem Avatar { get; private set; } =
        profile?.GetAvatar(source.UserId) ?? new AvatarImageItem();

    internal AvatarReference Reference => new(source.UserId, source.AvatarVersion, source.HasAvatar, source.AvatarCrop);

    internal void SetProfileSession(ProfileSession? profile)
    {
        Avatar = profile?.GetAvatar(source.UserId) ?? new AvatarImageItem();
        OnPropertyChanged(nameof(Avatar));
    }
}
