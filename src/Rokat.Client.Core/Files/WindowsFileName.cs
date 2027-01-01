namespace Rokat.Client.Core.Files;

/// <summary>Identifies Windows device names, including names followed by a file extension.</summary>
public static class WindowsFileName
{
    public static bool IsReserved(string name)
    {
        var deviceStem = name.Split('.', 2)[0].TrimEnd(' ');
        return deviceStem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            deviceStem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            deviceStem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            deviceStem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            deviceStem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            deviceStem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase) ||
            (deviceStem.Length == 4 && (deviceStem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                                        deviceStem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
             "123456789¹²³".Contains(deviceStem[3]));
    }
}
