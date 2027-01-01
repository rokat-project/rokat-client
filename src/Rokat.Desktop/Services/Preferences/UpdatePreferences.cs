using System.Text.Json;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Updates;
using Rokat.Desktop.Infrastructure.Storage;
using Serilog;

namespace Rokat.Desktop.Services.Preferences;

/// <summary>Stores only the update mode and check outcome, readable before profile unlock. Dismissals stay in the protected shell file.</summary>
internal sealed record UpdatePreferences(UpdateMode Mode = UpdateMode.Automatic, DateTimeOffset? CheckedAt = null,
    bool ClientFound = false, string? DismissedFailure = null, ReleaseCheckFailure LastFailure = ReleaseCheckFailure.None, string? SeenSuccessfulUpdateId = null)
{
    private static string FilePath => DesktopDataDirectory.File("update-preferences.json");

    public static UpdatePreferences Load()
    {
        try
        {
            var value = JsonSerializer.Deserialize(DesktopProfileFiles.Read(FilePath), RokatDesktopJsonContext.Default.UpdatePreferences);
            return value is not null && Enum.IsDefined(value.Mode) ? value : new UpdatePreferences(UpdateMode.Manual);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new UpdatePreferences();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Logger.WriteSafeFailure(error, "LoadUpdatePreferences");
            return new UpdatePreferences(UpdateMode.Manual);
        }
    }

    public bool Save()
    {
        try
        {
            DesktopJsonFile.Write(FilePath, this, RokatDesktopJsonContext.Default.UpdatePreferences);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Logger.WriteSafeFailure(error, "SaveUpdatePreferences");
            return false;
        }
    }
}
