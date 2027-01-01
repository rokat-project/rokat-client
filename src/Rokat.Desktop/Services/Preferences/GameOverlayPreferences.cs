using System.Collections.Frozen;
using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Storage;
using Serilog;

namespace Rokat.Desktop.Services.Preferences;

/// <summary>Stores local overlay placement and explicit per-game preferences without recording process history.</summary>
internal sealed class GameOverlayPreferences
{
    internal const int DefaultBackgroundOpacityPercent = 50;
    internal const int DefaultOpacityPercent = 50;

    private static string FilePath => DesktopDataDirectory.File("game-overlay.json");

    public bool Enabled { get; init; } = true;
    public double OffsetX { get; set; } = GameOverlaySettingsSnapshot.DefaultOffsetX;
    public double? OffsetY { get; set; }
    public int BackgroundOpacityPercent { get; set; } = DefaultBackgroundOpacityPercent;
    public int OpacityPercent { get; set; } = DefaultOpacityPercent;
    public int ScalePercent { get; set; } = 90;
    public HashSet<string> DisabledGames { get; set; } = new(StringComparer.Ordinal);
    public HashSet<string> EnabledGames { get; set; } = new(StringComparer.Ordinal);

    public GameOverlaySettingsSnapshot Snapshot()
    {
        return new GameOverlaySettingsSnapshot(Enabled, OffsetX, OffsetY,
            BackgroundOpacityPercent, OpacityPercent, ScalePercent,
            DisabledGames.ToFrozenSet(StringComparer.Ordinal))
        { EnabledGames = EnabledGames.ToFrozenSet(StringComparer.Ordinal) };
    }

    public static GameOverlayPreferences Load()
    {
        var value = DesktopJsonFile.Read<GameOverlayPreferences>(FilePath, RokatDesktopJsonContext.Default.GameOverlayPreferences) ??
                    new GameOverlayPreferences();
        value.OffsetX = double.IsFinite(value.OffsetX)
            ? Math.Clamp(value.OffsetX, 0, 100_000)
            : GameOverlaySettingsSnapshot.DefaultOffsetX;
        value.OffsetY = value.OffsetY is { } top && double.IsFinite(top)
            ? Math.Clamp(top, 0, 100_000)
            : null;
        value.BackgroundOpacityPercent = Math.Clamp(value.BackgroundOpacityPercent, 0, 100);
        value.OpacityPercent = Math.Clamp(value.OpacityPercent, 0, 100);
        value.ScalePercent = Math.Clamp(value.ScalePercent, 50, 200);
        value.DisabledGames = [with(StringComparer.Ordinal), .. (value.DisabledGames ?? []).Where(id => !string.IsNullOrWhiteSpace(id))];
        value.EnabledGames = [with(StringComparer.Ordinal), .. (value.EnabledGames ?? []).Where(id => !string.IsNullOrWhiteSpace(id))];
        return value;
    }

    public bool Save()
    {
        try
        {
            DesktopJsonFile.Write(FilePath, this, RokatDesktopJsonContext.Default.GameOverlayPreferences);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Logger.WriteSafeFailure(error, "SaveGameOverlayPreferences");
            return false;
        }
    }
}

/// <summary>Applies the global overlay switch, explicit local choices and finally the catalog default.</summary>
public sealed record GameOverlaySettingsSnapshot(
    bool Enabled,
    double OffsetX,
    double? OffsetY,
    int BackgroundOpacityPercent,
    int OpacityPercent,
    int ScalePercent,
    IReadOnlySet<string> DisabledGames)
{
    public const double DefaultOffsetX = 24;

    public static double DefaultTop(double viewportHeight, double overlayHeight)
    {
        return viewportHeight * 0.4 - overlayHeight / 2;
    }

    public double Opacity => OpacityPercent / 100d;
    public double OverlayScale => ScalePercent / 100d;
    public IReadOnlySet<string> EnabledGames { get; init; } = FrozenSet<string>.Empty;

    public bool IsEnabledFor(string applicationId, bool enabledByDefault = true)
    {
        return Enabled && AllowsGame(applicationId, enabledByDefault, EnabledGames, DisabledGames);
    }

    internal static bool AllowsGame(string id, bool defaultValue, IReadOnlySet<string> allowed, IReadOnlySet<string> blocked) =>
        !blocked.Contains(id) && (defaultValue || allowed.Contains(id));
}
