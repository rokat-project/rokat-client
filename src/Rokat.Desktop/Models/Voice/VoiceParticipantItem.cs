using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Profile;
using Rokat.Desktop.Services.Profiles;

namespace Rokat.Desktop.Models.Voice;

/// <summary>Preserves the local gain and speaking indicator while the server refreshes voice membership.</summary>
public sealed partial class VoiceParticipantItem(
    VoiceParticipantResponse participant,
    Action<float> setGain,
    float initialGain = 1,
    ProfileSession? profile = null) : ObservableObject
{
    public AvatarImageItem Avatar { get; private set; } =
        profile?.GetAvatar(participant.UserId) ?? new AvatarImageItem();

    public Guid UserId { get; } = participant.UserId;
    public Guid SessionId { get; internal set; } = participant.SessionId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BotMediaDescription))]
    public partial bool IsBot { get; set; } = participant.IsBot;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BotMediaDescription))]
    public partial string MediaAccessState { get; set; } = participant.MediaAccessState;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BotMediaDescription))]
    public partial IReadOnlyList<string> ReceiveSources { get; set; } = participant.ReceiveSources ?? [];

    public TextValue BotMediaDescription => BotMediaPresentation.Describe(MediaAccessState);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Initials))]
    public partial string DisplayName { get; set; } = participant.DisplayName;

    public string Initials => DisplayNameInitials.FromDisplayName(DisplayName);

    [ObservableProperty] public partial bool IsSpeaking { get; set; }
    [ObservableProperty] public partial bool IsLocal { get; set; }
    [ObservableProperty] public partial bool IsDeafened { get; set; } = participant.IsDeafened;
    [ObservableProperty] public partial bool IsScreenSharing { get; set; }
    [ObservableProperty] public partial bool IsWatchingOwnStream { get; internal set; }

    [ObservableProperty]
    public partial double VoiceRingOpacity { get; private set; }

    public void UpdateVoiceLevel(double level, double elapsed)
    {
        VoiceRingOpacity = Math.Max(level, VoiceRingOpacity - elapsed / 0.5);
    }

    [ObservableProperty]
    public partial VoiceMicrophoneState MicrophoneState { get; set; } = VoiceMicrophoneState.Unknown;

    [ObservableProperty] public partial double Volume { get; set; } = initialGain * 100;

    partial void OnVolumeChanged(double value)
    {
        setGain((float)(value / 100));
    }

    internal void SetProfileSession(ProfileSession? session)
    {
        Avatar = session?.GetAvatar(UserId) ?? new AvatarImageItem();
        OnPropertyChanged(nameof(Avatar));
    }
}
