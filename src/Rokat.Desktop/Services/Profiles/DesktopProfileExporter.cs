using Rokat.Client.Application.Connections;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.Infrastructure.Storage;

namespace Rokat.Desktop.Services.Profiles;

/// <summary>Applies Desktop profile-protection guards before invoking the shared archive writer.</summary>
internal static class DesktopProfileExporter
{
    public static async Task ExportAsync(string destination, PasswordCredentialStore store,
        CancellationToken cancellationToken, bool overwrite = true)
    {
        await DesktopProfileFiles.ProtectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (store.HasPassword && (store.IsLocalProtectionPending || !DesktopProfileFiles.IsOpen))
                throw new IOException("Profile file protection must finish before export.");
            await ProfileArchiveExporter.ExportAsync(destination, DesktopDataDirectory.Root, store,
                    DesktopProfileFiles.Adapter, DesktopProfileFiles.IsManaged, static _ => false, cancellationToken, overwrite)
                .ConfigureAwait(false);
        }
        finally
        {
            DesktopProfileFiles.ProtectionGate.Release();
        }
    }
}
