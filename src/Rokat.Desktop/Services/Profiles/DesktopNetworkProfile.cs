using Rokat.Client.Application.Network;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Profile;
using Rokat.Desktop.Services.Preferences;
using Rokat.Desktop.Themes;

namespace Rokat.Desktop.Services.Profiles;

/// <summary>Maps the explicit Network allowlist to desktop preferences without copying device or privacy settings.</summary>
internal static class DesktopNetworkProfile
{
    internal static NetworkProfileCard Capture(ProfileEditorSnapshot snapshot) =>
        new(snapshot.DisplayName, snapshot.AboutMe, snapshot.CustomStatus, snapshot.AccentColor,
            [.. snapshot.Links], snapshot.AvatarCrop, snapshot.BannerCrop, snapshot.Avatar, snapshot.Banner,
            snapshot.SelectedPresence);

    internal static NetworkAppearance Capture(DesktopShellPreferences preferences) =>
        new(LocalizationService.Current.Language, preferences.ThemeId, preferences.ElementCornerRadius,
            preferences.AnimationsEnabled, preferences.UiTextScalePercent, preferences.ChatTextScalePercent,
            preferences.IconScalePercent, preferences.SpacingScalePercent, preferences.CatalogCardsView,
            [.. preferences.NewsFeedDisabledServerInstanceIds.Order()]);

    internal static void Apply(DesktopShellPreferences target, NetworkAppearance incoming, NetworkAppearance? before)
    {
        var current = Capture(target);
        if (incoming.Language is "en" or "ru" && (before is null || current.Language == before.Language))
        {
            LanguagePreferences.Save(incoming.Language);
            LocalizationService.Current.Language = incoming.Language;
        }
        if (DesktopThemeOption.All.Any(theme => theme.Id == incoming.Theme) &&
            (before is null || current.Theme == before.Theme)) target.ThemeId = incoming.Theme;
        if (incoming.CornerRadius is >= 0 and <= DesktopShellPreferences.MaximumElementCornerRadius &&
            (before is null || current.CornerRadius == before.CornerRadius))
            target.ElementCornerRadius = incoming.CornerRadius;
        if (before is null || current.Animations == before.Animations) target.AnimationsEnabled = incoming.Animations;
        if (incoming.TextScale is >= 80 and <= 140 && (before is null || current.TextScale == before.TextScale))
            target.UiTextScalePercent = incoming.TextScale;
        if (incoming.ChatScale is >= 80 and <= 160 && (before is null || current.ChatScale == before.ChatScale))
            target.ChatTextScalePercent = incoming.ChatScale;
        if (incoming.IconScale is >= 80 and <= 140 && (before is null || current.IconScale == before.IconScale))
            target.IconScalePercent = incoming.IconScale;
        if (incoming.SpacingScale is >= 80 and <= 130 && (before is null || current.SpacingScale == before.SpacingScale))
            target.SpacingScalePercent = incoming.SpacingScale;
        if (target.UiTextScalePercent != 100 || target.ChatTextScalePercent != 100 ||
            target.IconScalePercent != 100 || target.SpacingScalePercent != 100) target.AutomaticUiScalingEnabled = false;
        if (before is null || current.CatalogCards == before.CatalogCards) target.CatalogCardsView = incoming.CatalogCards;
        if (before is null || current.DisabledFeeds.SequenceEqual(before.DisabledFeeds))
            target.NewsFeedDisabledServerInstanceIds = [.. incoming.DisabledFeeds];
        target.Save();
    }
}
