using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Services.Preferences;
using Rokat.Desktop.Themes;

namespace Rokat.Desktop.Infrastructure.Appearance;

/// <summary>Applies the shell's appearance preferences to Avalonia resources and coalesces live scale updates.</summary>
internal sealed class DesktopAppearanceResources(DesktopShellPreferences preferences)
{
    private DispatcherTimer? _readabilityTimer;

    internal void ApplyInitialSettings()
    {
        ApplyCornerRadius();
        ApplyAutomaticScaling();
        ApplyAnimations();
        ApplyTheme();
        ApplyReadability();
    }

    internal void Apply(DesktopAppearanceChange change)
    {
        switch (change)
        {
            case DesktopAppearanceChange.Theme:
                ApplyTheme();
                break;
            case DesktopAppearanceChange.CornerRadius:
                ApplyCornerRadius();
                break;
            case DesktopAppearanceChange.Animations:
                ApplyAnimations();
                break;
            case DesktopAppearanceChange.AutomaticScaling:
                ApplyAutomaticScaling();
                break;
            case DesktopAppearanceChange.Readability:
                ApplyReadability();
                break;
            case DesktopAppearanceChange.ScheduledReadability:
                ScheduleReadability();
                break;
            default:
                return;
        }
    }

    private void ApplyCornerRadius()
    {
        if (Application.Current is { } application) ApplyCornerRadius(application, preferences.ElementCornerRadius);
    }

    internal static void ApplyCornerRadius(Application application, int value)
    {
        var radius = new CornerRadius(value);
        application.Resources["ControlCornerRadius"] = radius;
        application.Resources["OverlayCornerRadius"] = radius;
    }

    private void ApplyTheme()
    {
        if (Application.Current is { } application) DesktopThemeOption.FromId(preferences.ThemeId).Apply(application);
    }

    private void ApplyAnimations() => UiMotion.SetRequested(preferences.AnimationsEnabled);

    private void ApplyAutomaticScaling() => UiScale.SetAutomatic(preferences.AutomaticUiScalingEnabled);

    /// <summary>Publishes current readability values as dynamic resources for the shell styles.</summary>
    private void ApplyReadability()
    {
        if (Application.Current is not { } application) return;
        var uiTextScale = preferences.UiTextScalePercent / 100d;
        var chatTextScale = preferences.ChatTextScalePercent / 100d;
        var spacingScale = preferences.SpacingScalePercent / 100d;
        var iconScale = preferences.IconScalePercent / 100d;
        var catalogTileLineHeight = 18d * uiTextScale;
        application.Resources["RokatUiFontSize"] = 15d * uiTextScale;
        application.Resources["RokatSecondaryFontSize"] = 13d * uiTextScale;
        application.Resources["RokatCatalogTileLineHeight"] = catalogTileLineHeight;
        application.Resources["RokatCatalogTileNameHeight"] = Math.Max(36d, 2 * catalogTileLineHeight);
        application.Resources["RokatSettingsNarrowNavigationWidth"] = 204d * Math.Max(1d, uiTextScale);
        application.Resources["RokatChatFontSize"] = 16d * chatTextScale;
        application.Resources["RokatChatLineHeight"] = 24d * chatTextScale;
        application.Resources["RokatChatTitleFontSize"] = 18d * chatTextScale;
        application.Resources["RokatChatAuthorFontSize"] = 16d * chatTextScale;
        application.Resources["RokatChatReplyFontSize"] = 14d * chatTextScale;
        application.Resources["RokatChatSmallFontSize"] = 13d * chatTextScale;
        application.Resources["RokatChatTinyFontSize"] = 12d * chatTextScale;
        application.Resources["RokatChatEmojiFontSize"] = 16d * chatTextScale;
        application.Resources["RokatChatSingleEmojiFontSize"] = 48d * chatTextScale;
        application.Resources["RokatChatSingleEmojiLineHeight"] = 72d * chatTextScale;
        application.Resources["RokatReactionEmojiFontSize"] = 18d * chatTextScale;
        application.Resources["RokatReactionEmojiLineHeight"] = 28d * chatTextScale;
        application.Resources["RokatUiSpacing"] = 8d * spacingScale;
        application.Resources["RokatUiLargeSpacing"] = 22d * spacingScale;
        application.Resources["RokatSettingsSubtabRowMargin"] = new Thickness(32, 24, 32, 22d * spacingScale);
        application.Resources["RokatSettingsSubtabRowNarrowMargin"] = new Thickness(24, 24, 24, 22d * spacingScale);
        application.Resources["RokatSettingsCardPadding"] = new Thickness(14d * spacingScale);
        application.Resources["RokatProfileSettingsMaxWidth"] = 960d + 316d + 22d * spacingScale;
        application.Resources["RokatSettingsSectionSpacing"] = 14d * spacingScale;
        application.Resources["RokatSettingsItemSpacing"] = 24d * spacingScale;
        application.Resources["RokatSettingsFieldSpacing"] = 12d * spacingScale;
        application.Resources["RokatControlPadding"] = new Thickness(12d * spacingScale, 8d * spacingScale);
        application.Resources["RokatSectionTitleSize"] = 18d * uiTextScale;
        application.Resources["RokatPageTitleSize"] = 24d * uiTextScale;
        application.Resources["RokatStartupTitleSize"] = 48d * uiTextScale;
        application.Resources["RokatIconTransform"] = new ScaleTransform(iconScale, iconScale);
        application.Resources["RokatVoiceStatusIconSize"] = 16d * iconScale;
    }


    private void ScheduleReadability()
    {
        if (Application.Current is null) return;
        _readabilityTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(60), DispatcherPriority.Background,
            (_, _) =>
            {
                _readabilityTimer?.Stop();
                ApplyReadability();
            });
        _readabilityTimer.Stop();
        _readabilityTimer.Start();
    }

    internal void StopReadabilityUpdates()
    {
        _readabilityTimer?.Stop();
        _readabilityTimer = null;
    }
}
