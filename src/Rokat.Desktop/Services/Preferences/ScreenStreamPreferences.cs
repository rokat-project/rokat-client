using Rokat.Client.Application.Diagnostics;
using Rokat.Desktop.Infrastructure.Storage;
using Serilog;

namespace Rokat.Desktop.Services.Preferences;

/// <summary>Remembers independent screen encoding choices locally without persisting a server publication grant.</summary>
internal sealed class ScreenStreamPreferences
{
    public string? ManualCodec { get; set; }

    public int ResolutionHeight { get; set; } = 1080;
    public int FramesPerSecond { get; set; } = 30;
    public int BitrateKbps { get; set; }
    private static string FilePath => DesktopDataDirectory.File("stream.json");

    public static ScreenStreamPreferences Load()
    {
        var value = DesktopJsonFile.Read<ScreenStreamPreferences>(FilePath, RokatDesktopJsonContext.Default.ScreenStreamPreferences) ??
                    new ScreenStreamPreferences();
        if (value.ManualCodec is not ("Av1" or "H264")) value.ManualCodec = null;
        if (value.ResolutionHeight != 0 &&
            !ScreenStreamSettingsPolicy.ResolutionHeights.Contains(value.ResolutionHeight))
            value.ResolutionHeight = 1080;
        if (value.FramesPerSecond is not (15 or 30 or 60)) value.FramesPerSecond = 30;
        if (value.BitrateKbps != 0 && !ScreenStreamSettingsPolicy.ManualBitratesKbps.Contains(value.BitrateKbps))
            value.BitrateKbps = 0;
        return value;
    }

    public void Save()
    {
        try
        {
            DesktopJsonFile.Write(FilePath, this, RokatDesktopJsonContext.Default.ScreenStreamPreferences);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Logger.WriteSafeFailure(error, "SaveScreenStreamPreferences");
        }
    }
}
