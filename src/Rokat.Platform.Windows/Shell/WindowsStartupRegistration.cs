using Microsoft.Win32;

namespace Rokat.Platform.Windows.Shell;

/// <summary>Manages the Rokat launch entry for the current Windows user.</summary>
public static class WindowsStartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string EntryName = "Rokat";
    private const int MaximumCommandLength = 260;

    public static bool IsRegistered()
    {
        if (!OperatingSystem.IsWindows()) return false;

        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        if (key?.GetValue(EntryName) is not string { Length: > 2 } command || command[0] != '"') return false;

        // A moved portable copy may leave a registration pointing to the old executable.
        var executableEnd = command.IndexOf('"', 1);
        return executableEnd > 1 && File.Exists(command[1..executableEnd]);
    }

    public static void SetRegistration(bool enabled, string? dataDirectory, string? executablePath = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();

        if (!enabled)
        {
            using var existingKey = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (existingKey is null) return;

            existingKey.DeleteValue(EntryName, throwOnMissingValue: false);
            // DeleteValue can suppress a Windows error, so confirm that the entry is gone.
            if (existingKey.GetValue(EntryName) is not null)
                throw new IOException("Cannot remove the Rokat entry from the Windows Run key.");
            return;
        }

        var executable = executablePath ?? Environment.ProcessPath;
        if (executable is null || !File.Exists(executable) ||
            string.Equals(Path.GetFileName(executable), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Windows startup requires the Rokat executable.");

        var command = QuotePath(executable);
        if (dataDirectory is not null) command += $" --data-directory {QuotePath(dataDirectory)}";
        if (command.Length > MaximumCommandLength)
            throw new PathTooLongException("The Windows startup command exceeds the Run key limit.");

        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true)
                        ?? throw new InvalidOperationException("Cannot open the Windows Run key for writing.");
        key.SetValue(EntryName, command, RegistryValueKind.String);
    }

    private static string QuotePath(string path)
    {
        if (path.Contains('"')) throw new InvalidOperationException("The Windows startup path contains a quote.");

        // A trailing backslash in a root directory must not escape the closing quote.
        var trailingBackslashes = path.Length - path.AsSpan().TrimEnd('\\').Length;
        return $"\"{path}{new string('\\', trailingBackslashes)}\"";
    }
}
