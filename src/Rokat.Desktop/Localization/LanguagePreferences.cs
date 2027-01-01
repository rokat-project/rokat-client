using System.Globalization;
using System.Text;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Localization;
using Rokat.Desktop.Infrastructure.Storage;
using Serilog;

namespace Rokat.Desktop.Localization;

/// <summary>Persists the selected desktop language, with an operating-system locale default.</summary>
internal static class LanguagePreferences
{
    private static string PreferencePath => DesktopDataDirectory.File("language.txt");
    private static int _loadFailureReported;
    private static int _saveFailureReported;

    public static string Load()
    {
        try
        {
            var language = Encoding.UTF8.GetString(DesktopProfileFiles.Read(PreferencePath)).Trim();
            Interlocked.Exchange(ref _loadFailureReported, 0);
            return Resolve(language, CultureInfo.CurrentUICulture);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (exception is not (FileNotFoundException or DirectoryNotFoundException)
                && Interlocked.Exchange(ref _loadFailureReported, 1) == 0)
                Log.Logger.WriteSafeFailure(exception, "LanguagePreferences", stage: "Load",
                    failureCode: "PreferenceUnavailable");
        }

        return Resolve(null, CultureInfo.CurrentUICulture);
    }

    /// <summary>An absent preference follows the OS; an unsupported explicit locale uses English.</summary>
    internal static string Resolve(string? selected, CultureInfo systemCulture) =>
        string.IsNullOrWhiteSpace(selected) ? ClientLanguage.Normalize(systemCulture.Name) : ClientLanguage.Normalize(selected);

    public static void Save(string language)
    {
        try
        {
            DesktopProfileFiles.Write(PreferencePath, Encoding.UTF8.GetBytes(language));
            Interlocked.Exchange(ref _saveFailureReported, 0);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (Interlocked.Exchange(ref _saveFailureReported, 1) == 0)
                Log.Logger.WriteSafeFailure(exception, "LanguagePreferences",
                    stage: "Save", failureCode: "PreferenceUnavailable");
        }
    }
}
