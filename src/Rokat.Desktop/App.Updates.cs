using Avalonia.Threading;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Application.Updates;
using Rokat.Client.Core.Updates;
using Rokat.Client.Transport.Http;
using Rokat.Contracts.Updates;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Services.Updates;
using Rokat.Desktop.ViewModels.Shell;
using Rokat.Desktop.Views.Shell;

namespace Rokat.Desktop;

public sealed partial class App
{
    private UpdateSettingsViewModel CreateUpdates(MainWindow window)
    {
        var keys = ReleaseManifestVerifier.EmbeddedKeys(typeof(App).Assembly);
        var directory = DesktopDataDirectory.File("updates");
        var service = new UpdateService(
            new GitHubReleaseSource(ReleaseProduct.WindowsClient, keys, directory), new DesktopUpdateInstaller(), directory);
        return new UpdateSettingsViewModel(service, address => window.LaunchUriIfAvailableAsync(address,
            error => _logger.WriteSafeFailure(error, "OpenReleasePage")),
            serverSource: new GitHubReleaseSource(ReleaseProduct.LinuxServer, keys, directory))
        {
            ExitForUpdate = () => Dispatcher.UIThread.Post(window.Close),
            ConfirmRestart = version => window.IsVisible
                ? new UpdateRestartWindow(version).ShowDialog<bool>(window)
                : Task.FromResult(false),
            ShowReleaseNotes = release => window.IsVisible
                ? new ReleaseNotesWindow(release).ShowDialog<bool>(window)
                : Task.FromResult(false)
        };
    }
}
