using Rokat.Client.Application.Connections;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Services.Statistics;

namespace Rokat.Desktop.Services.Profiles;

/// <summary>Adapts Desktop profile paths and vault activation to the shared archive importer.</summary>
internal static class DesktopProfileImporter
{
    public static Task<bool> ImportAsync(string source, string? profilePassword, ProfileDeviceUnlock? deviceUnlock,
        Func<PasswordCredentialStore, CancellationToken, Task> unlockRestored, CancellationToken token) =>
        ProfileArchiveImporter.ImportAsync(source, DesktopDataDirectory.Root, DesktopProfileFiles.IsManaged,
            DesktopProfileFiles.EnumerateManagedFiles, profilePassword, deviceUnlock, unlockRestored,
            requireEmptyDestination: false, token: token, beforePublish: InstallationImportMarker.Record);

    public static Task<bool> ReplaceAsync(string source, string? profilePassword, ProfileDeviceUnlock? deviceUnlock,
        PasswordCredentialStore destination, CancellationToken token) =>
        ProfileArchiveImporter.ReplaceAsync(source, DesktopDataDirectory.Root, DesktopProfileFiles.IsManaged,
            DesktopProfileFiles.EnumerateManagedFiles, profilePassword, deviceUnlock, destination, token,
            InstallationImportMarker.Record);
}
