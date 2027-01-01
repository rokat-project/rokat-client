using Avalonia.Media;
using Avalonia.Media.Immutable;
using Rokat.Client.Core.Appearance;
using Rokat.Desktop.Themes;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Projects a draft server accent onto an immutable sample of an application theme.</summary>
public sealed class ServerAppearanceAccentPreview
{
    public ServerAppearanceAccentPreview(DesktopThemeOption theme, string? draftColor, string? savedColor)
    {
        Theme = theme;
        if (!ServerAccentPalette.TryCreate(draftColor?.Trim(), out var palette) &&
            !ServerAccentPalette.TryCreate(savedColor?.Trim(), out palette))
        {
            var fallback = ((ISolidColorBrush)theme.PreviewAccent).Color;
            ServerAccentPalette.TryCreate($"#{fallback.R:X2}{fallback.G:X2}{fallback.B:X2}", out palette);
        }

        var accent = Color.Parse(palette!.AccentColor);
        AccentBrush = new ImmutableSolidColorBrush(accent);
    }

    public DesktopThemeOption Theme { get; }
    public IBrush AccentBrush { get; }
}
