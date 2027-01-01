namespace Rokat.Desktop.Infrastructure.Storage;

/// <summary>Resolves local profile files in the default or configured data directory.</summary>
public static class DesktopDataDirectory
{
    public static string Root { get; private set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rokat");

    public static bool IsCustom { get; private set; }

    public static string File(string name)
    {
        return Path.Combine(Root, name);
    }

    public static void Configure(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        IsCustom = true;
    }
}
