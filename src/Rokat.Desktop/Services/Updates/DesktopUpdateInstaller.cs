using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Application.Updates;
using Rokat.Client.Core.Updates;
using Rokat.Desktop.Infrastructure.Storage;
using Rokat.Desktop.Services.Preferences;
using Rokat.PortableUpdate;
using Serilog;

namespace Rokat.Desktop.Services.Updates;

/// <summary>Starts the installed helper without a shell or elevation. The helper owns the switch after desktop shutdown.</summary>
internal sealed class DesktopUpdateInstaller : IUpdateInstaller
{
    private readonly string? _root = PortableUpdateEnvironment.TryGetRoot();
    private static string Helper => Path.Combine(AppContext.BaseDirectory, "Rokat.Updater.exe");
    public bool IsAvailable => OperatingSystem.IsWindows() && _root is not null && File.Exists(Helper);
    public bool IsInUse => _root is not null && PortableUpdateEnvironment.HasOtherInstances(_root);

    public static bool TryApplyAtStartup(string[] arguments)
    {
        if (!ClientBuild.SupportsAutomaticUpdates || PortableUpdateEnvironment.ConsumeSkipOnce()) return false;
        try
        {
            var installer = new DesktopUpdateInstaller();
            if (!installer.IsAvailable || !UpdatePolicy.ShouldApplyAtStartup(UpdatePreferences.Load().Mode,
                    installer.ReadStatus()) || installer.IsInUse) return false;
            installer.StartApply(arguments);
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException
            or InvalidDataException or Win32Exception)
        {
            Log.Logger.WriteSafeFailure(error, "ApplyStagedUpdate");
            return false;
        }
    }

    public InstalledUpdateState ReadStatus()
    {
        if (_root is null) return new InstalledUpdateState(null, null);
        var status = PortableUpdateEnvironment.GetStatus(_root);
        var successful = status.SuccessfulVersion == ClientBuild.Version;
        return new InstalledUpdateState(status.StagedVersion, status.FailedVersion,
            successful ? status.SuccessfulVersion : null, successful ? status.SuccessfulUpdateId : null,
            status.PendingVersion == ClientBuild.Version);
    }

    public async Task StageAsync(DownloadedRelease package, bool retry, CancellationToken token)
    {
        var start = Command("stage");
        start.ArgumentList.Add("--package");
        start.ArgumentList.Add(package.PackagePath);
        start.ArgumentList.Add("--manifest");
        start.ArgumentList.Add(package.ManifestPath);
        if (DesktopDataDirectory.IsCustom)
        {
            start.ArgumentList.Add("--data-directory");
            start.ArgumentList.Add(DesktopDataDirectory.Root);
        }
        if (retry) start.ArgumentList.Add("--retry");
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Cannot start the update helper.");
        // Once started, let the helper finish its atomic operation before retiring the input files.
        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        switch (process.ExitCode)
        {
            case 2:
                throw new PortableUpdateBusyException();
            case 3:
                throw new PortableUpdateRetryRequiredException();
            case 4:
                throw new UnauthorizedAccessException("Cannot write to the installation directory.");
            case 5:
                throw new IOException("Insufficient installation space.", unchecked((int)0x80070070));
            case 6:
                throw new InvalidDataException("Release package verification failed.");
        }
        if (process.ExitCode != 0) throw new IOException("The update helper rejected the package or could not stage it.");
    }

    public void Apply() => StartApply(DesktopDataDirectory.IsCustom ? ["--data-directory", DesktopDataDirectory.Root] : []);

    private void StartApply(IReadOnlyList<string> arguments)
    {
        var start = Command("apply");
        start.ArgumentList.Add("--wait-pid");
        start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("Cannot start the update helper.");
    }

    private ProcessStartInfo Command(string command)
    {
        if (!IsAvailable || _root is null) throw new InvalidOperationException("The update helper is unavailable.");
        var start = new ProcessStartInfo(Helper) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(command);
        start.ArgumentList.Add("--root");
        start.ArgumentList.Add(_root);
        return start;
    }
}
