using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Profile;
using Rokat.Client.Core.Transport;
using Rokat.Desktop.Infrastructure.Appearance;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Profile;
using Serilog;

namespace Rokat.Desktop.ViewModels.Profile;

/// <summary>Edits a complete profile draft, validates it and drives the shared card preview before one atomic save.</summary>
public sealed partial class ProfileEditorViewModel : ObservableObject, IDisposable
{
    private readonly Func<ProfileEditorSnapshot, ProfileEditorSnapshot, CancellationToken, Task<ProfileEditorSnapshot>> _save;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DateTimeOffset _previewLastSeenAt = DateTimeOffset.UtcNow.AddHours(-2);
    private Func<bool, CancellationToken, Task<ProfileAvatarContent?>>? _imagePicker;
    private Func<ProfileAvatarContent, ProfileCropDto, CancellationToken, Task<ProfileCropDto?>>? _avatarCropEditor;
    private Func<ProfileAvatarContent, ProfileCropDto, CancellationToken, Task<ProfileCropDto?>>? _bannerCropEditor;
    private ProfileEditorSnapshot? _saved;
    private string? _editingLinkLabel;
    private string? _editingLinkUrl;
    private bool _editingLinkIsNew;
    private bool _canAppendLink = true;
    private bool _loading;
    private bool _disposed;
    private long _draftRevision;
    private long _changeRevision;

    public ProfileEditorViewModel(
        Func<ProfileEditorSnapshot, ProfileEditorSnapshot, CancellationToken, Task<ProfileEditorSnapshot>> save)
    {
        _save = save;
        PropertyChanged += OnDraftChanged;
        Strings.CultureMessenger.Register<ProfileEditorViewModel, Strings.CultureChangedMessage>(this,
            static (recipient, _) => recipient.OnCultureChanged());
        Links.CollectionChanged += (_, _) =>
        {
            NotifyAddLinkState();
            EditLinkCommand.NotifyCanExecuteChanged();
            MoveLinkUpCommand.NotifyCanExecuteChanged();
            MoveLinkDownCommand.NotifyCanExecuteChanged();
            RefreshPreview();
            NotifyDraftState();
        };
        Load(new ProfileEditorSnapshot("", "", "", "#6755CA", null, null, new ProfileCropDto(), new ProfileCropDto(),
            [], false, false));
    }

    public ProfileCardViewModel Preview { get; } = new() { IsPreview = true };
    public PresenceSelectorViewModel? PresenceSelector { get; init; }
    public ObservableCollection<ProfileLinkEditorItem> Links { get; } = [];
    internal event Action<ProfileLinkEditorItem>? LinkValidationFailed;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EditLinkCommand))]
    public partial ProfileLinkEditorItem? EditingLink { get; private set; }

    public IReadOnlyList<ProfileAccentChoice> AccentChoices { get; } =
    [
        new("#6755CA", "ProfileColorPurple"), new("#E59235", "ProfileColorOrange"), new("#279781", "ProfileColorGreen"),
        new("#4279C5", "ProfileColorBlue"), new("#BD5382", "ProfileColorPink")
    ];

    [ObservableProperty] public partial string DisplayName { get; set; } = string.Empty;
    [ObservableProperty] public partial string AboutMe { get; set; } = string.Empty;
    [ObservableProperty] public partial string CustomStatus { get; set; } = string.Empty;
    [ObservableProperty] public partial string AccentColor { get; set; } = "#6755CA";
    [ObservableProperty] public partial double AvatarX { get; set; } = .5;
    [ObservableProperty] public partial double AvatarY { get; set; } = .5;
    [ObservableProperty] public partial double AvatarScale { get; set; } = 1;
    [ObservableProperty] public partial double BannerX { get; set; } = .5;
    [ObservableProperty] public partial double BannerY { get; set; } = .5;
    [ObservableProperty] public partial double BannerScale { get; set; } = 1;

    // Onboarding renders before the shell applies the shared playback preference.
    public bool DisableProfileAnimations => _saved?.DisableProfileAnimations ?? false;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanAddLink))]
    [NotifyCanExecuteChangedFor(nameof(AddLinkCommand))]
    [NotifyCanExecuteChangedFor(nameof(EditLinkCommand))]
    public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial TextValue? Error { get; set; }
    [ObservableProperty] public partial TextValue? Status { get; set; }

    public bool HasAvatar => Avatar is not null;
    public bool HasBanner => Banner is not null;
    public ProfileAvatarContent? Avatar { get; private set; }
    public ProfileAvatarContent? Banner { get; private set; }
    public bool CanAddLink => !IsBusy && _canAppendLink;
    public bool ErrorIsValidation => Error?.ResourceKey is
        "OnboardingNameInvalid" or "ProfileTextInvalid" or "ProfileColorInvalid" or "ProfileLinksInvalid";
    public bool HasDisplayNameError => Error?.ResourceKey == "OnboardingNameInvalid";
    public bool HasOtherValidationError => ErrorIsValidation && !HasDisplayNameError;
    internal event Action? NameValidationFailed;

    [RelayCommand]
    private void DismissError() => Error = null;

    [RelayCommand]
    private void DismissStatus() => Status = null;

    public string AboutMeCount => $"{AboutMe.Length} / {ProfileConstants.MaximumAboutMeLength}";

    public bool HasChanges => _saved is { } saved &&
                              (DisplayName != saved.DisplayName || AboutMe != saved.AboutMe ||
                               CustomStatus != saved.CustomStatus ||
                               !string.Equals(AccentColor, saved.AccentColor, StringComparison.OrdinalIgnoreCase) ||
                               !ReferenceEquals(Avatar, saved.Avatar) || !ReferenceEquals(Banner, saved.Banner) ||
                               new ProfileCropDto(AvatarX, AvatarY, AvatarScale) != saved.AvatarCrop ||
                               new ProfileCropDto(BannerX, BannerY, BannerScale) != saved.BannerCrop ||
                               !Links.Select(link => new ProfileLinkDto(link.Label, link.Url))
                                   .SequenceEqual(saved.Links));

    public void SetImagePicker(Func<bool, CancellationToken, Task<ProfileAvatarContent?>>? picker)
    {
        _imagePicker = picker;
    }

    public void SetAvatarCropEditor(
        Func<ProfileAvatarContent, ProfileCropDto, CancellationToken, Task<ProfileCropDto?>>? editor)
    {
        _avatarCropEditor = editor;
    }

    public void SetBannerCropEditor(
        Func<ProfileAvatarContent, ProfileCropDto, CancellationToken, Task<ProfileCropDto?>>? editor)
    {
        _bannerCropEditor = editor;
    }

    public void Load(ProfileEditorSnapshot snapshot)
    {
        ++_draftRevision;
        _loading = true;
        try
        {
            EditingLink = null;
            _editingLinkLabel = _editingLinkUrl = null;
            _editingLinkIsNew = false;
            _saved = snapshot with { Links = (ProfileLinkDto[])[.. snapshot.Links], ManualGames = snapshot.ManualGames?.ToArray() };
            DisplayName = snapshot.DisplayName;
            AboutMe = snapshot.AboutMe;
            CustomStatus = snapshot.CustomStatus;
            AccentColor = snapshot.AccentColor;
            Avatar = snapshot.Avatar;
            Banner = snapshot.Banner;
            AvatarX = snapshot.AvatarCrop.X;
            AvatarY = snapshot.AvatarCrop.Y;
            AvatarScale = snapshot.AvatarCrop.Scale;
            BannerX = snapshot.BannerCrop.X;
            BannerY = snapshot.BannerCrop.Y;
            BannerScale = snapshot.BannerCrop.Scale;
            OnPropertyChanged(nameof(DisableProfileAnimations));
            foreach (var link in Links) link.PropertyChanged -= OnLinkChanged;
            Links.Clear();
            foreach (var link in snapshot.Links) AddLinkItem(link.Label, link.Url);
            AddLinkCommand.NotifyCanExecuteChanged();
            EditLinkCommand.NotifyCanExecuteChanged();
            Error = Status = null;
        }
        finally
        {
            _loading = false;
        }

        NotifyMedia();
        RefreshPreview();
        NotifyDraftState();
        UpdateAccentSelection();
    }

    public ProfileEditorSnapshot CreateSnapshot()
    {
        if (!AccentColor.TryNormalizeOpaqueRgbHex(out var accent))
            throw new ProfileEditorValidationException("ProfileColorInvalid");
        ProfileDraft draft;
        try
        {
            draft = new ProfileDraft(DisplayName, AboutMe, CustomStatus, accent,
                DraftLinks(),
                new ProfileCropDto(AvatarX, AvatarY, AvatarScale), new ProfileCropDto(BannerX, BannerY, BannerScale));
        }
        catch (ProfileDraftException exception)
        {
            throw new ProfileEditorValidationException(exception.Failure switch
            {
                ProfileDraftFailure.Name => "OnboardingNameInvalid",
                ProfileDraftFailure.Text => "ProfileTextInvalid",
                ProfileDraftFailure.Color => "ProfileColorInvalid",
                ProfileDraftFailure.Links => "ProfileLinksInvalid",
                _ => "ProfileImageInvalid"
            });
        }

        return new ProfileEditorSnapshot(draft.DisplayName, draft.AboutMe, draft.CustomStatus, draft.AccentColor,
            Avatar, Banner,
            draft.AvatarCrop, draft.BannerCrop, draft.Links, _saved?.HideGameActivity ?? false,
            DisableProfileAnimations, _saved?.ManualGames);
    }

    public async Task<bool> SaveDraftAsync(CancellationToken token = default)
    {
        if (IsBusy || _disposed) return false;
        IsBusy = true;
        Error = Status = null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        var revision = _draftRevision;
        var changes = _changeRevision;
        try
        {
            var snapshot = CreateSnapshot();
            var saved = await _save(_saved!, snapshot, linked.Token);
            if (_disposed || revision != _draftRevision) return false;
            if (changes != _changeRevision)
            {
                _saved = snapshot;
                NotifyDraftState();
                return true;
            }

            Load(saved);
            Status = TextValue.Resource("ProfileDraftSaved");
            return true;
        }
        catch (ProfileEditorValidationException error)
        {
            if (!_disposed && revision == _draftRevision)
            {
                if (error.ResourceKey == "ProfileLinksInvalid" &&
                    (EditingLink is { IsValid: false } ? EditingLink : Links.FirstOrDefault(row => !row.IsValid)) is { } link)
                {
                    if (!ReferenceEquals(EditingLink, link))
                    {
                        if (EditingLink is { } current) current.IsEditing = false;
                        BeginLinkEdit(link, isNew: false);
                    }
                    link.ValidationRequested = true;
                    LinkValidationFailed?.Invoke(link);
                }
                else
                {
                    Error = TextValue.Resource(error.ResourceKey);
                    if (HasDisplayNameError) NameValidationFailed?.Invoke();
                }
            }
            return false;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception exception)
        {
            Log.Logger.WriteSafeFailure(exception, "SaveLocalProfile", Serilog.Events.LogEventLevel.Error);
            if (!_disposed && revision == _draftRevision) Error = TextValue.Resource("ProfileSaveFailed");
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        if (_saved is not null && !IsBusy) Load(_saved);
    }

    [RelayCommand]
    private Task ChooseAvatarAsync()
    {
        return ChooseImageAsync(false);
    }

    [RelayCommand]
    private Task OpenAvatarEditorAsync()
    {
        return HasAvatar ? EditImageCropAsync(false) : ChooseImageAsync(false);
    }

    [RelayCommand]
    private Task ChooseBannerAsync()
    {
        return ChooseImageAsync(true);
    }

    [RelayCommand]
    private Task OpenBannerEditorAsync()
    {
        return HasBanner ? EditImageCropAsync(true) : ChooseImageAsync(true);
    }

    private async Task EditImageCropAsync(bool banner)
    {
        var content = banner ? Banner : Avatar;
        var editor = banner ? _bannerCropEditor : _avatarCropEditor;
        if (content is null || editor is null || IsBusy || _disposed) return;
        IsBusy = true;
        Error = Status = null;
        var revision = _draftRevision;
        try
        {
            var crop = await editor(content,
                banner
                    ? new ProfileCropDto(BannerX, BannerY, BannerScale)
                    : new ProfileCropDto(AvatarX, AvatarY, AvatarScale), _lifetime.Token);
            if (crop is not null && !_disposed && revision == _draftRevision) ApplyCrop(crop, banner);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (error is not (InvalidDataException or ArgumentException))
                Log.Logger.WriteSafeFailure(error, "CropProfileImage", stage: banner ? "Banner" : "Avatar");
            if (!_disposed && revision == _draftRevision) Error = TextValue.Resource("ProfileImageInvalid");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void ApplyCrop(ProfileCropDto crop, bool banner, bool mediaChanged = false)
    {
        _loading = true;
        try
        {
            if (banner)
            {
                BannerX = crop.X;
                BannerY = crop.Y;
                BannerScale = crop.Scale;
            }
            else
            {
                AvatarX = crop.X;
                AvatarY = crop.Y;
                AvatarScale = crop.Scale;
            }
        }
        finally
        {
            _loading = false;
        }

        if (mediaChanged) NotifyMedia();
        RefreshPreview();
        NotifyDraftState();
    }

    [RelayCommand]
    private void RemoveAvatar()
    {
        Avatar = null;
        ApplyCrop(new ProfileCropDto(), false, true);
    }

    [RelayCommand]
    private void RemoveBanner()
    {
        Banner = null;
        ApplyCrop(new ProfileCropDto(), true, true);
    }

    [RelayCommand(CanExecute = nameof(CanAddLink))]
    private void AddLink()
    {
        if (!CanAddLink) return;
        if (EditingLink is { } current) current.IsEditing = false;
        var link = new ProfileLinkEditorItem();
        link.PropertyChanged += OnLinkChanged;
        BeginLinkEdit(link, isNew: true);
        Links.Add(link);
    }

    [RelayCommand]
    private void RemoveLink(ProfileLinkEditorItem? link)
    {
        if (link is null) return;
        if (ReferenceEquals(EditingLink, link))
        {
            EditingLink = null;
            _editingLinkLabel = _editingLinkUrl = null;
            _editingLinkIsNew = false;
        }
        link.PropertyChanged -= OnLinkChanged;
        Links.Remove(link);
        AddLinkCommand.NotifyCanExecuteChanged();
        EditLinkCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanEditLink))]
    private void EditLink(ProfileLinkEditorItem? link)
    {
        if (link is null || !Links.Contains(link)) return;
        BeginLinkEdit(link, isNew: false);
    }

    [RelayCommand]
    private void CancelLinkEdit(ProfileLinkEditorItem? link)
    {
        if (link is null || !ReferenceEquals(EditingLink, link)) return;
        var isNew = _editingLinkIsNew;
        var label = _editingLinkLabel;
        var url = _editingLinkUrl;
        link.IsEditing = false;
        EditingLink = null;
        _editingLinkLabel = _editingLinkUrl = null;
        _editingLinkIsNew = false;
        if (isNew)
        {
            link.PropertyChanged -= OnLinkChanged;
            Links.Remove(link);
        }
        else
        {
            link.Label = label ?? string.Empty;
            link.Url = url ?? string.Empty;
        }
    }

    private bool CanEditLink(ProfileLinkEditorItem? link) =>
        !IsBusy && EditingLink is null && link is not null && Links.Contains(link);

    private void BeginLinkEdit(ProfileLinkEditorItem link, bool isNew)
    {
        EditingLink = link;
        _editingLinkLabel = link.Label;
        _editingLinkUrl = link.Url;
        _editingLinkIsNew = isNew;
        link.ValidationRequested = !isNew && !link.IsValid;
        link.IsEditing = true;
    }

    private bool CanMoveLinkUp(ProfileLinkEditorItem? link)
    {
        return link is not null && Links.IndexOf(link) > 0;
    }

    private bool CanMoveLinkDown(ProfileLinkEditorItem? link)
    {
        return link is not null && Links.IndexOf(link) is >= 0 and var index &&
               index < Links.Count - 1;
    }

    [RelayCommand(CanExecute = nameof(CanMoveLinkUp))]
    private void MoveLinkUp(ProfileLinkEditorItem? link) => MoveLinkByOffset(link, -1);

    [RelayCommand(CanExecute = nameof(CanMoveLinkDown))]
    private void MoveLinkDown(ProfileLinkEditorItem? link) => MoveLinkByOffset(link, 1);

    internal bool MoveLinkTo(ProfileLinkEditorItem link, int destination) =>
        !IsBusy && MoveLink(Links.IndexOf(link), destination);

    internal bool MoveLinkByOffset(ProfileLinkEditorItem? link, int offset)
    {
        var index = link is null ? -1 : Links.IndexOf(link);
        return MoveLink(index, index + offset);
    }

    private bool MoveLink(int index, int destination)
    {
        if (index < 0) return false;
        destination = Math.Clamp(destination, 0, Links.Count - 1);
        if (index != destination) Links.Move(index, destination);
        return true;
    }

    [RelayCommand]
    private void SetAccent(string? value)
    {
        if (value is not null) AccentColor = value;
    }

    private async Task ChooseImageAsync(bool banner)
    {
        if (_imagePicker is null || IsBusy || _disposed) return;
        IsBusy = true;
        Error = Status = null;
        var revision = _draftRevision;
        try
        {
            var content = await _imagePicker(banner, _lifetime.Token);
            if (content is null || _disposed || revision != _draftRevision) return;
            if (content.Bytes.Length >
                (banner ? ProfileConstants.MaximumBannerUploadBytes : AvatarConstants.MaximumUploadBytes))
                throw new ProfileEditorValidationException(banner ? "ProfileBannerTooLarge" : "ProfileAvatarTooLarge");
            var editor = banner ? _bannerCropEditor : _avatarCropEditor;
            var crop = editor is null
                ? new ProfileCropDto()
                : await editor(content, new ProfileCropDto(), _lifetime.Token);
            if (crop is null || _disposed || revision != _draftRevision) return;
            if (banner) Banner = content;
            else Avatar = content;
            ApplyCrop(crop, banner, true);
        }
        catch (ProfileEditorValidationException error)
        {
            if (!_disposed && revision == _draftRevision) Error = TextValue.Resource(error.ResourceKey);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (error is not (InvalidDataException or ArgumentException))
                Log.Logger.WriteSafeFailure(error, "LoadProfileImage", stage: banner ? "Banner" : "Avatar");
            if (!_disposed && revision == _draftRevision) Error = TextValue.Resource("ProfileImageInvalid");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void AddLinkItem(string label, string url)
    {
        var row = new ProfileLinkEditorItem { Label = label, Url = url };
        row.PropertyChanged += OnLinkChanged;
        Links.Add(row);
    }

    private void OnLinkChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(ProfileLinkEditorItem.Label) or nameof(ProfileLinkEditorItem.Url))) return;
        if (Error?.ResourceKey == "ProfileLinksInvalid") Error = null;
        NotifyAddLinkState();
        RefreshPreview();
        NotifyDraftState();
    }

    private IEnumerable<ProfileLinkDto> DraftLinks() =>
        Links.Select(link => new ProfileLinkDto(link.Label, link.Url));

    private void NotifyAddLinkState()
    {
        var canAppend = ProfileDraft.CanAppendLink(DraftLinks());
        if (_canAppendLink == canAppend) return;
        _canAppendLink = canAppend;
        OnPropertyChanged(nameof(CanAddLink));
        AddLinkCommand.NotifyCanExecuteChanged();
    }

    private void NotifyDraftState()
    {
        if (_loading || _disposed) return;
        ++_changeRevision;
        OnPropertyChanged(nameof(HasChanges));
        if (Status is not null) Status = null;
    }

    private void OnDraftChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(Error):
                OnPropertyChanged(nameof(ErrorIsValidation));
                OnPropertyChanged(nameof(HasDisplayNameError));
                OnPropertyChanged(nameof(HasOtherValidationError));
                return;
            case nameof(DisplayName) when HasDisplayNameError &&
                                           !string.IsNullOrWhiteSpace(DisplayName) && DisplayName.Trim().Length <= 128:
                Error = null;
                break;
            case nameof(AboutMe):
                OnPropertyChanged(nameof(AboutMeCount));
                break;
            case nameof(AccentColor):
                UpdateAccentSelection();
                break;
        }

        if (args.PropertyName is not (nameof(DisplayName) or nameof(AboutMe) or nameof(CustomStatus) or nameof(AccentColor)
            or
            nameof(AvatarX) or nameof(AvatarY) or nameof(AvatarScale) or nameof(BannerX) or nameof(BannerY)
            or nameof(BannerScale))) return;

        RefreshPreview();
        NotifyDraftState();
    }

    private void UpdateAccentSelection()
    {
        foreach (var choice in AccentChoices)
            choice.IsSelected = choice.Color.Equals(AccentColor, StringComparison.OrdinalIgnoreCase);
    }

    private void OnCultureChanged()
    {
        RefreshPreview();
    }

    private void RefreshPreview()
    {
        if (_loading || _disposed) return;
        Preview.Apply(new MemberCardDto(Guid.Empty, DisplayName, null, false,
                [
                    new MemberRoleDto(Guid.Empty, Strings.Get("UiMember"), 0, "#279781"),
                    new MemberRoleDto(Guid.Empty, Strings.Get("UiModerator"), 1, "#A78BFA")
                ],
                AboutMe: AboutMe, CustomStatus: CustomStatus,
                AccentColor: AccentColor,
                Links: (ProfileLinkDto[])[.. Links.Where(link => link.IsValid)
                    .Select(link => new ProfileLinkDto(link.Label.Trim(), link.Url.Trim()))],
                AvatarCrop: new ProfileCropDto(AvatarX, AvatarY, AvatarScale),
                BannerCrop: new ProfileCropDto(BannerX, BannerY, BannerScale),
                JoinedAt: _previewLastSeenAt.AddMonths(-6), LastSeenAt: _previewLastSeenAt),
            new Services.Profiles.AvatarImageItem(), avatarContent: Avatar, bannerContent: Banner);
    }

    private void NotifyMedia()
    {
        OnPropertyChanged(nameof(Avatar));
        OnPropertyChanged(nameof(Banner));
        OnPropertyChanged(nameof(HasAvatar));
        OnPropertyChanged(nameof(HasBanner));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        Preview.Dispose();
        PropertyChanged -= OnDraftChanged;
        Strings.CultureMessenger.Unregister<Strings.CultureChangedMessage>(this);
        foreach (var link in Links) link.PropertyChanged -= OnLinkChanged;
        _imagePicker = null;
        _avatarCropEditor = null;
        _bannerCropEditor = null;
    }
}
