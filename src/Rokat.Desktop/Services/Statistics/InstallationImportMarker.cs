using Rokat.Desktop.Infrastructure.Storage;

namespace Rokat.Desktop.Services.Statistics;

/// <summary>Records a local import before profile data is published. This file is never part of a profile archive.</summary>
internal static class InstallationImportMarker
{
    private static string FilePath => DesktopDataDirectory.File("installation-imported");

    internal static bool Exists => File.Exists(FilePath);

    internal static void Record() =>
        DesktopProfileFiles.WriteAsync(FilePath, [1], replace: true, CancellationToken.None).GetAwaiter().GetResult();
}
