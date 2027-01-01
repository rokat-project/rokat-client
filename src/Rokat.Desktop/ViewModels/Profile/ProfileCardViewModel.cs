using System.Collections.ObjectModel;
using System.Windows.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Client.Core.Profile;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Appearance;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Profile;
using Rokat.Desktop.Services.Profiles;

namespace Rokat.Desktop.ViewModels.Profile;

/// <summary>Presents one server profile and advances its game clock locally while its card is visible.</summary>
public sealed partial class ProfileCardViewModel : ObservableObject, IDisposable
{
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private MemberCardDto _source = new(Guid.Empty, string.Empty, null, false, []);
    private bool _disposed;
    private Func<Uri, Task>? _linkLauncher;

    public ProfileCardViewModel()
    {
        _clock.Tick += OnClockTick;
        Strings.CultureMessenger.Register<ProfileCardViewModel, Strings.CultureChangedMessage>(this,
            static (recipient, _) => recipient.OnCultureChanged());
    }

    public Guid UserId => _source.UserId;
    public bool IsPreview { get; init; }
    public string DisplayName => _source.DisplayName;
    public bool IsBot => _source.IsBot;
    public string? NicknameColor => RoleNicknameAppearance.Resolve(_source.Roles);

    public string Initials => DisplayNameInitials.FromDisplayName(DisplayName);

    public string? AboutMe => _source.AboutMe;
    public bool HasAboutMe => !string.IsNullOrWhiteSpace(AboutMe);
    public string? CustomStatus => _source.CustomStatus;
    public bool HasCustomStatus => !string.IsNullOrWhiteSpace(CustomStatus);
    public bool IsOnline => _source.IsOnline;
    public PresenceStatus Presence => _source.Presence;
    public TextValue PresenceText => PresencePresentation.Text(_source.Presence);

    public PresenceSelectorViewModel? PresenceSelector
    {
        get;
        set
        {
            SetProperty(ref field, value);
            OnPropertyChanged(nameof(CanChangePresence));
        }
    }

    public bool CanChangePresence => PresenceSelector is not null;
    public string? AccentColor => _source.AccentColor;
    public AvatarImageItem Avatar { get; private set; } = new();
    public ProfileAvatarContent? AvatarContent { get; private set; }
    public ProfileAvatarContent? BannerContent { get; private set; }
    public bool HasAvatar => AvatarContent is not null || Avatar.HasImage;
    public bool HasBanner => BannerContent is not null;
    private bool _avatarLoading, _bannerLoading;
    public bool IsAvatarLoading => (Avatar.IsLoading || (_avatarLoading && _source.AvatarUrl is not null)) && !HasAvatar;
    public bool IsBannerLoading => _bannerLoading && !HasBanner && _source.BannerUrl is not null;
    public bool ShowAvatar => HasAvatar || IsAvatarLoading;
    public bool ShowBanner => HasBanner || IsBannerLoading;

    public void SetMediaLoading(bool value)
    {
        SetMediaLoading(value, value);
    }

    public void SetMediaLoading(bool avatar, bool banner)
    {
        _avatarLoading = avatar;
        _bannerLoading = banner;
        foreach (var property in new[]
                     { nameof(IsAvatarLoading), nameof(IsBannerLoading), nameof(ShowAvatar), nameof(ShowBanner) })
            OnPropertyChanged(property);
    }

    public ProfileCropDto AvatarCrop => _source.AvatarCrop.OrDefaultCrop();
    public ProfileCropDto BannerCrop => _source.BannerCrop.OrDefaultCrop();

    public ObservableCollection<MemberRoleDto> Roles { get; } = [];
    public ObservableCollection<ProfileLinkDto> Links { get; } = [];
    public bool HasRoles => Roles.Count > 0;
    public bool HasLinks => Links.Count > 0;

    public TextValue JoinedAtText => _source.JoinedAt is { } joined
        ? TextValue.Raw(joined.ToLocalTime().ToString("d", Strings.Culture))
        : TextValue.Resource("UiNoData");

    public string? JoinedAtTooltip => _source.JoinedAt?.ToLocalTime().ToString("f", Strings.Culture);

    public TextValue LastSeenText => IsOnline || _source.Presence == PresenceStatus.Invisible
        ? PresenceText
        : _source.LastSeenAt is { } seen
            ? TextValue.Resource("ProfileLastSeenValue", seen.ToLocalTime().ToString("g", Strings.Culture))
            : TextValue.Resource("UiNoData");

    public string? LastSeenTooltip => _source.LastSeenAt?.ToLocalTime().ToString("f", Strings.Culture);
    public bool HasGame => IsOnline && _source.GameActivity is not null;
    public string? GameName => _source.GameActivity?.Name;
    public string? GameId => _source.GameActivity?.GameId;
    public string? GameDetails => _source.GameActivity?.Details;
    public string? GameState => _source.GameActivity?.State;
    public bool HasGameDetails => !string.IsNullOrWhiteSpace(GameDetails);
    public bool HasGameState => !string.IsNullOrWhiteSpace(GameState);

    public string GameElapsed
    {
        get
        {
            if (_source.GameActivity?.StartedAt is not { } start) return string.Empty;
            var elapsed = DateTimeOffset.UtcNow - start;
            if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
            return $"{(long)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        }
    }

    public bool HasGameElapsed => _source.GameActivity?.StartedAt is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    public partial ICommand? EditCommand { get; set; }

    public bool CanEdit => EditCommand is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanLaunchGame))]
    public partial ICommand? LaunchGameCommand { get; set; }

    public bool CanLaunchGame => HasGame && LaunchGameCommand is not null && LaunchGameCommand.CanExecute(null);

    internal void SetLinkLauncher(Func<Uri, Task>? launcher) => _linkLauncher = launcher;

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task OpenLinkAsync(ProfileLinkDto? link)
    {
        var launcher = _linkLauncher;
        if (launcher is null || link is null || !ProfileDraft.IsValidLinkLabel(link.Label) ||
            !ProfileDraft.TryGetLinkAddress(link.Url, out var uri)) return;

        await launcher(uri);
    }

    public void Apply(MemberCardDto source, AvatarImageItem avatar,
        ProfileAvatarContent? avatarContent = null, ProfileAvatarContent? bannerContent = null)
    {
        Avatar.PropertyChanged -= OnAvatarChanged;
        _source = source;
        Avatar = avatar;
        Avatar.ApplyProfileAccent(source.AccentColor, source.ProfileVersion);
        AvatarContent = avatarContent;
        BannerContent = bannerContent;
        Avatar.PropertyChanged += OnAvatarChanged;
        Roles.Clear();
        foreach (var role in source.Roles.Where(role => role.Id != BuiltInRoleIds.Everyone)) Roles.Add(role);
        Links.Clear();
        foreach (var link in source.Links ?? [])
            if (link is not null && ProfileDraft.IsValidLinkLabel(link.Label) && ProfileDraft.IsValidLinkUrl(link.Url))
                Links.Add(link);
        foreach (var property in new[]
                 {
                     nameof(UserId), nameof(DisplayName), nameof(IsBot), nameof(NicknameColor), nameof(Initials),
                     nameof(AboutMe),
                     nameof(HasAboutMe),
                     nameof(CustomStatus), nameof(HasCustomStatus), nameof(IsOnline), nameof(Presence),
                     nameof(PresenceText), nameof(AccentColor),
                     nameof(Avatar), nameof(AvatarContent), nameof(BannerContent),
                     nameof(HasAvatar), nameof(HasBanner),
                     nameof(AvatarCrop), nameof(BannerCrop), nameof(HasRoles), nameof(HasLinks), nameof(JoinedAtText),
                     nameof(JoinedAtTooltip),
                     nameof(LastSeenText), nameof(LastSeenTooltip), nameof(HasGame), nameof(GameName), nameof(GameId),
                     nameof(GameDetails), nameof(GameState),
                     nameof(HasGameDetails), nameof(HasGameState), nameof(GameElapsed), nameof(HasGameElapsed),
                     nameof(CanLaunchGame)
                 })
            OnPropertyChanged(property);
        SetMediaLoading(_avatarLoading, _bannerLoading);
    }

    public void SetMedia(ProfileAvatarContent? avatar, ProfileAvatarContent? banner)
    {
        AvatarContent = avatar;
        BannerContent = banner;
        OnPropertyChanged(nameof(AvatarContent));
        OnPropertyChanged(nameof(BannerContent));
        OnPropertyChanged(nameof(HasAvatar));
        OnPropertyChanged(nameof(HasBanner));
        SetMediaLoading(_avatarLoading, _bannerLoading);
    }

    public void SetVisible(bool visible)
    {
        if (_disposed) return;
        if (visible) _clock.Start();
        else _clock.Stop();
    }

    private void OnClockTick(object? sender, EventArgs args)
    {
        if (HasGame) OnPropertyChanged(nameof(GameElapsed));
    }

    private void OnAvatarChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        OnPropertyChanged(nameof(HasAvatar));
        SetMediaLoading(_avatarLoading, _bannerLoading);
    }

    private void OnCultureChanged()
    {
        OnPropertyChanged(nameof(PresenceText));
        OnPropertyChanged(nameof(JoinedAtText));
        OnPropertyChanged(nameof(JoinedAtTooltip));
        OnPropertyChanged(nameof(LastSeenText));
        OnPropertyChanged(nameof(LastSeenTooltip));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _linkLauncher = null;
        _clock.Stop();
        _clock.Tick -= OnClockTick;
        Avatar.PropertyChanged -= OnAvatarChanged;
        Strings.CultureMessenger.Unregister<Strings.CultureChangedMessage>(this);
    }
}
