using System.Security;
using Microsoft.Win32;
using Rokat.Client.Application.Diagnostics;
using Serilog;

namespace Rokat.Desktop.SingleInstance;

/// <summary>Registers the published desktop executable as the current user's rokat URI handler.</summary>
internal static class WindowsUriSchemeRegistration
{
    private const string SchemeKey = @"Software\Classes\rokat";

    /// <summary>Installs an idempotent per-user handler without requiring elevation.</summary>
    public static void RegisterIfAvailable(string? executablePath)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(executablePath)) return;

        try
        {
            var normalizedPath = Path.GetFullPath(executablePath);
            var executableName = Path.GetFileName(normalizedPath);
            if (!File.Exists(normalizedPath) ||
                !(string.Equals(executableName, "Rokat.exe", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(executableName, "Rokat.Desktop.exe", StringComparison.OrdinalIgnoreCase)))
                return;

            using var scheme = Registry.CurrentUser.CreateSubKey(SchemeKey, true);
            if (scheme is null) return;

            scheme.SetValue(string.Empty, "URL:Rokat Connection", RegistryValueKind.String);
            scheme.SetValue("URL Protocol", string.Empty, RegistryValueKind.String);
            using var command = scheme.CreateSubKey(@"shell\open\command", true);
            if (command is null) return;

            command.SetValue(string.Empty, $"\"{normalizedPath}\" \"%1\"", RegistryValueKind.String);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or SecurityException
                                          or ArgumentException or NotSupportedException)
        {
            Log.Logger.WriteSafeFailure(error, "RegisterRokatUriScheme");
        }
    }
}
