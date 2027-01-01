using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Administration;
using Rokat.Desktop.Models.Servers;
using Rokat.Desktop.Themes;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Describes the local server appearance preview and validates its draft colors.</summary>
public sealed partial class AdministrationViewModel
{
    private static readonly string[] AppearancePreviewLabels =
    [
        "ServerAbout", "AdminAppearancePreviewChannels", "AdminAppearancePreviewTabs", "UiAddServer",
        "DiscoveryTitle", "AdminAppearancePreviewWebsite"
    ];

    private static readonly PropertyChangedEventArgs[] AppearancePreviewChanges =
    [
        new(nameof(HasBannerAppearance)),
        new(nameof(HasCoverAppearance)),
        new(nameof(LightAccentPreview)),
        new(nameof(DarkAccentPreview)),
        new(nameof(CanRemoveServerBanner)),
        new(nameof(CanRemoveServerCover)),
        new(nameof(BannerAppearanceState)),
        new(nameof(CoverAppearanceState)),
        new(nameof(ShowBannerAppearanceState)),
        new(nameof(ShowCoverAppearanceState)),
        new(nameof(BannerChooseReplaceLabel)),
        new(nameof(CoverChooseReplaceLabel)),
        new(nameof(IsLightAccentInvalid)),
        new(nameof(IsDarkAccentInvalid)),
        new(nameof(IsCoverColorInvalid)),
        new(nameof(LightAccentHint)),
        new(nameof(DarkAccentHint)),
        new(nameof(CoverColorHint)),
        new(nameof(ShowCoverColorHint))
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AppearancePreviewLabel), nameof(ShowAppearanceAboutPreview),
        nameof(ShowAppearanceChannelsPreview), nameof(ShowAppearanceTabsPreview), nameof(ShowAppearanceAddServerPreview),
        nameof(ShowAppearanceDiscoveryPreview), nameof(ShowAppearanceWebsitePreview), nameof(IsIconOnlyPreview))]
    public partial int AppearancePreviewIndex { get; private set; }

    public TextValue AppearancePreviewLabel => TextValue.Resource(AppearancePreviewLabels[AppearancePreviewIndex]);
    public bool ShowAppearanceAboutPreview => AppearancePreviewIndex == 0;
    public bool ShowAppearanceChannelsPreview => AppearancePreviewIndex == 1;
    public bool ShowAppearanceTabsPreview => AppearancePreviewIndex == 2;
    public bool ShowAppearanceAddServerPreview => AppearancePreviewIndex == 3;
    public bool ShowAppearanceDiscoveryPreview => AppearancePreviewIndex == 4;
    public bool ShowAppearanceWebsitePreview => AppearancePreviewIndex == 5;
    public bool IsIconOnlyPreview => ShowAppearanceDiscoveryPreview || ShowAppearanceWebsitePreview;

    [RelayCommand]
    private void PreviousAppearancePreview() =>
        AppearancePreviewIndex = (AppearancePreviewIndex + AppearancePreviewLabels.Length - 1) % AppearancePreviewLabels.Length;

    [RelayCommand]
    private void NextAppearancePreview() =>
        AppearancePreviewIndex = (AppearancePreviewIndex + 1) % AppearancePreviewLabels.Length;

    public string AppearancePreviewInitials => ServerTabInitials.FromName(BannerPreview?.Name);

    // The web catalog takes the first two Unicode code points, including those within one word.
    public string AppearanceWebsiteInitials => string.Concat((BannerPreview?.Name ?? string.Empty)
        .Trim().EnumerateRunes().Take(2)).ToUpperInvariant();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AppearancePreviewArtwork))]
    public partial ServerAppearanceArtworkPreview AppearanceArtwork { get; private set; } =
        ServerAppearanceArtworkPreview.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AppearancePreviewArtwork))]
    public partial bool PreviewWithoutCover { get; set; }

    public ServerAppearanceArtworkPreview AppearancePreviewArtwork => PreviewWithoutCover
        ? AppearanceArtwork with
        {
            CoverContent = null,
            CoverCrop = null,
            IsCoverLoading = false,
            ShowDefaultCoverDots = AppearanceArtwork.CoverColor is null
        }
        : AppearanceArtwork;

    private void RefreshAppearanceArtwork()
    {
        var published = BannerPreview;
        var cover = CoverDraftContent ?? (ShowPublishedCover ? published?.CoverContent : null);
        var color = HasValidAppearanceCoverColor ? NormalizedCoverColor : null;
        AppearanceArtwork = new ServerAppearanceArtworkPreview(
            BannerDraftImage ?? (ShowPublishedBanner ? published?.Banner : null),
            HasBannerDraftImage ? BannerDraftCrop : null,
            cover, HasCoverDraftImage ? CoverDraftCrop : published?.CoverCrop, color,
            ShowPublishedBanner && published?.IsBannerLoading == true,
            ShowPublishedCover && published?.IsCoverLoading == true,
            cover is null && color is null && (!ShowPublishedCover || published?.ShowDefaultCoverDots == true))
        {
            BannerContent = HasBannerDraftImage ? _bannerSource : ShowPublishedBanner ? published?.BannerContent : null
        };
    }

    public bool HasBannerAppearance => !_removeBanner && (HasBannerDraftImage || _hasPublishedBanner);
    public bool HasCoverAppearance => !_removeCover && (HasCoverDraftImage || _hasPublishedCover);
    public TextValue BannerChooseReplaceLabel =>
        TextValue.Resource(HasBannerAppearance ? "UiReplace" : "UiChooseImage");
    public TextValue CoverChooseReplaceLabel =>
        TextValue.Resource(HasCoverAppearance ? "UiReplace" : "ServerCoverChoose");
    public bool CanRemoveServerBanner => CanEdit && HasBannerAppearance;
    public bool CanRemoveServerCover => CanEdit && HasCoverAppearance;
    private bool HasValidAppearanceCoverColor => NormalizedCoverColor.Length > 0 && !IsCoverColorInvalid;

    public ServerAppearanceAccentPreview LightAccentPreview => new(DesktopThemeOption.Niva, LightAccent,
        _savedAppearance.Light);

    public ServerAppearanceAccentPreview DarkAccentPreview => new(DesktopThemeOption.Nox, DarkAccent,
        _savedAppearance.Dark);

    public TextValue BannerAppearanceState => TextValue.Resource(
        _removeBanner && _hasPublishedBanner ? "AdminAppearanceImageRemoved" :
        !HasBannerAppearance ? "AdminAppearanceImageNone" :
        _hasBannerCropDraft || _bannerContent is not null ? "UiUnsavedChanges" :
        "AdminAppearanceImageSaved");

    public TextValue CoverAppearanceState => TextValue.Resource(
        _removeCover && _hasPublishedCover ? "AdminAppearanceImageRemoved" :
        !HasCoverAppearance ? "AdminAppearanceImageNone" :
        _hasCoverCropDraft || _coverContent is not null ? "UiUnsavedChanges" :
        "AdminAppearanceImageSaved");

    public bool ShowBannerAppearanceState => BannerAppearanceState.ResourceKey != "AdminAppearanceImageSaved";
    public bool ShowCoverAppearanceState => CoverAppearanceState.ResourceKey != "AdminAppearanceImageSaved";

    public bool IsLightAccentInvalid => !IsAccentColor(LightAccent);
    public bool IsDarkAccentInvalid => !IsAccentColor(DarkAccent);
    public bool IsCoverColorInvalid => NormalizedCoverColor.Length > 0 && !IsAccentColor(CoverColorDraft);

    public TextValue LightAccentHint => TextValue.Resource(IsLightAccentInvalid
        ? "AdminAppearanceColorInvalid"
        : "AdminAppearanceColorFormat");

    public TextValue DarkAccentHint => TextValue.Resource(IsDarkAccentInvalid
        ? "AdminAppearanceColorInvalid"
        : "AdminAppearanceColorFormat");

    public TextValue CoverColorHint => TextValue.Resource(IsCoverColorInvalid ? "AdminAppearanceColorInvalid" :
        NormalizedCoverColor.Length == 0 ? "ServerCoverColorEmptyHint" :
        "AdminAppearanceColorFormat");

    public bool ShowCoverColorHint => IsCoverColorInvalid || NormalizedCoverColor.Length == 0;

    private void OnAppearanceArtworkChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(Servers.ServerDetailsViewModel.Banner):
            case nameof(Servers.ServerDetailsViewModel.BannerContent):
            case nameof(Servers.ServerDetailsViewModel.CoverContent):
            case nameof(Servers.ServerDetailsViewModel.CoverCrop):
            case nameof(Servers.ServerDetailsViewModel.IsBannerLoading):
            case nameof(Servers.ServerDetailsViewModel.IsCoverLoading):
            case nameof(Servers.ServerDetailsViewModel.ShowDefaultCoverDots):
                RefreshAppearanceArtwork();
                break;
            case nameof(Servers.ServerDetailsViewModel.Name):
                OnPropertyChanged(nameof(AppearancePreviewInitials));
                OnPropertyChanged(nameof(AppearanceWebsiteInitials));
                break;
        }
    }

    private void RefreshAppearancePreview()
    {
        RefreshAppearanceArtwork();
        foreach (var change in AppearancePreviewChanges) OnPropertyChanged(change);
        RemoveBannerCommand.NotifyCanExecuteChanged();
        RemoveCoverCommand.NotifyCanExecuteChanged();
    }
}
