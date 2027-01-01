using System.ComponentModel;
using System.Diagnostics;
using Rokat.Contracts.Updates;

namespace Rokat.PortableUpdate;

/// <summary>Stages signed releases and switches the portable installation after the desktop exits.</summary>
public static class PortableUpdater
{
    /// <summary>Verifies and stages a complete release. An explicitly retried failure may be staged again.</summary>
    public static void Stage(string root, string package, string manifest, IEnumerable<string> trustedKeys,
        bool retry = false, string? dataDirectory = null)
    {
        var keys = trustedKeys.ToArray();
        var version = PortablePackage.VerifyManifest(manifest, package, keys);
        var store = new PortableUpdateStore(root);
        _ = store.ReadState();
        store.EnsureMetadataDirectories();
        using (store.Lock(TimeSpan.FromSeconds(1))) store.TryResumeCleanup(store.ReadState());
        using var area = PortableStagingArea.Begin(store);
        var drive = new DriveInfo(Path.GetPathRoot(store.Root)!);
        if (drive.AvailableFreeSpace < PortablePackage.RequiredSpace(package, version))
            throw new PortableUpdateDiskFullException();
        foreach (var directory in new[] { store.Metadata, Path.Combine(store.Root, "versions"),
                     Path.Combine(store.Metadata, "staged"), Path.Combine(store.Metadata, "receipts"),
                     Path.Combine(store.Metadata, "leases") })
        {
            PortableUpdateStore.RejectLinks(directory);
            var probe = Path.Combine(directory, "write-probe-" + Guid.NewGuid().ToString("N"));
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            File.Delete(probe);
        }
        var incoming = area.DirectoryPath;
        var storedPackage = Path.Combine(incoming, "package.zip");
        var storedManifest = Path.Combine(incoming, "manifest.json");
        File.Copy(package, storedPackage, overwrite: false);
        File.Copy(manifest, storedManifest, overwrite: false);
        PortablePackage.VerifyStoredPackage(storedManifest, storedPackage, Path.GetFileName(package), version, keys);

        var payload = Path.Combine(incoming, "payload");
        Directory.CreateDirectory(payload);
        var receipt = PortablePackage.ReadPayload(storedPackage, version, payload);
        PortablePackage.VerifyFiles(payload, receipt);

        using var operation = store.Lock(TimeSpan.FromSeconds(15));
        var state = store.ReadState();
        if (!SemanticVersion.IsBelow(state.Current, version))
            throw new InvalidDataException("The update is not newer than the installed release.");
        if (state.Pending is not null) throw new PortableUpdateBusyException();
        // A second profile can finish downloading an older release after another desktop has staged a newer one.
        if (SemanticVersion.IsBelow(version, state.StagedVersion) || SemanticVersion.IsBelow(version, state.FailedVersion))
            throw new InvalidDataException("A newer release has already been verified for this installation.");
        if (state.FailedVersion == version && !retry) throw new PortableUpdateRetryRequiredException();

        var stagePath = store.StagePath(version);
        PortableUpdateStore.RejectLinks(stagePath);
        var replaceStage = false;
        if (Directory.Exists(stagePath))
        {
            var existingManifest = Path.Combine(stagePath, "manifest.json");
            var existingPackage = Path.Combine(stagePath, "package.zip");
            try
            {
                PortablePackage.VerifyStoredPackage(existingManifest, existingPackage, Path.GetFileName(package), version, keys);
                if (!File.ReadAllBytes(existingManifest).AsSpan().SequenceEqual(File.ReadAllBytes(storedManifest)))
                    throw new InvalidOperationException("A different release is already staged under this version.");
            }
            catch (Exception error) when (retry && error is InvalidDataException or FileNotFoundException)
            {
                replaceStage = true;
            }
        }

        var versionPath = store.VersionPath(version);
        PortableUpdateStore.RejectLinks(versionPath);
        if (Directory.Exists(versionPath))
        {
            try { PortablePackage.VerifyFiles(versionPath, receipt, store.ProfilesFor(version, dataDirectory)); }
            catch (InvalidDataException) when (retry && (state.StagedVersion == version || state.FailedVersion == version))
            {
                store.QueueCleanup("version", version);
                store.RepairVersion(version, payload, receipt, dataDirectory);
            }
        }
        // Until the atomic state write protects this version, either move may need to be undone.
        store.QueueCleanup("version", version);
        store.WriteReceipt(version, receipt);
        store.EnsureLease(version);
        if (!Directory.Exists(versionPath)) Directory.Move(payload, versionPath);

        store.QueueCleanup("stage", version);
        if (replaceStage) store.RemoveStage(version);
        if (!Directory.Exists(stagePath))
        {
            // Only the archive and signed manifest are retained with a staged release.
            if (Directory.Exists(payload)) PortableStagingArea.RemovePayload(payload);
            Directory.Move(incoming, stagePath);
        }
        var oldStage = state.StagedVersion;
        if (oldStage is not null && oldStage != version && oldStage != state.Current && oldStage != state.Previous)
        {
            store.QueueCleanup("stage", oldStage);
            store.QueueCleanup("version", oldStage);
        }
        store.WriteState(state with
        {
            StagedVersion = version,
            FailedVersion = retry ? null : state.FailedVersion,
            WasManualRestore = retry ? null : state.WasManualRestore
        });
        store.TryResumeCleanup(store.ReadState());
        store.Log("Staged " + version);
    }

    /// <summary>Hands the exact backup selected in the desktop to the existing offline recovery path.</summary>
    public static void Restore(string root, int waitPid, string previous, IReadOnlyList<string> arguments)
    {
        var store = new PortableUpdateStore(root);
        var current = store.ReadState().Current;
        WaitForDesktop(waitPid, Path.Combine(store.VersionPath(current), "Rokat.exe"));

        try
        {
            using (store.Lock(TimeSpan.FromSeconds(15)))
            {
                var state = store.ReadState();
                if (state.Current != current || state.Previous != previous)
                    throw new InvalidDataException("The selected backup is no longer available.");
                PortableLauncher.PrepareRecovery(store, state, arguments, manual: true);
            }

            // Own the trial so a failed first launch can reopen the requesting desktop.
            // As with --restore-previous, only the retained receipt is trusted for this switch.
            if (PortableLauncher.Supervise(root, arguments, []) is { } failure)
                throw new IOException(failure);
        }
        catch (Exception error)
        {
            store.Log("Offline recovery failed: " + error.GetType().Name);
            var state = store.ReadState();
            if (state.Current == current && state.Pending is null)
            {
                // Do not apply a staged upgrade on a failed request to go back.
                using var restarted = PortableLauncher.StartProcess(Path.Combine(store.VersionPath(current), "Rokat.exe"),
                    arguments, skipOnce: true, restoreFailed: true);
            }
            throw;
        }
    }

    /// <summary>Waits for the requesting desktop, revalidates the staged release, then starts the launcher.</summary>
    public static void Apply(string root, int waitPid, IReadOnlyList<string> arguments, IEnumerable<string> trustedKeys)
    {
        var store = new PortableUpdateStore(root);
        var initial = store.ReadState();
        WaitForDesktop(waitPid, Path.Combine(store.VersionPath(initial.Current), "Rokat.exe"));

        var switchPrepared = false;
        try
        {
            using (store.Lock(TimeSpan.FromSeconds(15)))
            {
                var state = store.ReadState();
                if (state.Pending is not null) throw new PortableUpdateBusyException();
                var version = state.StagedVersion ?? throw new InvalidDataException("No staged release.");
                if (state.FailedVersion == version) throw new PortableUpdateRetryRequiredException();
                if (!SemanticVersion.IsBelow(state.Current, version))
                    throw new InvalidDataException("The staged release is not newer than the installed release.");
                if (!File.Exists(store.LeasePath(state.Current)) || !File.Exists(store.LeasePath(version)))
                    throw new InvalidDataException("The portable installation is missing a version lease.");
                var leases = store.LockAllVersionLeases();
                try
                {
                    var profile = PortableLauncher.ProfilePath(arguments);
                    PortablePackage.ValidateStaged(store, version, trustedKeys, profile);
                    store.WriteState(state with
                    {
                        Pending = version,
                        PendingDataDirectory = profile,
                        AttemptToken = null,
                        AttemptPid = null,
                        AttemptStartTicks = null
                    });
                    switchPrepared = true;
                    store.Log("Switch requested for " + version);
                }
                finally { foreach (var lease in leases) lease.Dispose(); }
            }

            using var launcher = PortableLauncher.StartProcess(Path.Combine(store.Root, "Rokat.exe"), arguments);
        }
        catch (Exception error)
        {
            // The requesting desktop has already exited. Record the failure and start the old version.
            // The one-shot environment flag also prevents a retry loop if the state cannot be written.
            var current = initial.Current;
            try
            {
                using var operation = store.Lock(TimeSpan.FromSeconds(15));
                var state = store.ReadState();
                if (state.AttemptToken is not null || state.Current != initial.Current ||
                    state.Pending is not null && !switchPrepared)
                    throw new UpdateOwnedByAnotherProcessException();
                current = state.Current;
                if (error is not PortableUpdateBusyException)
                {
                    store.RecordFailure(state);
                    store.Log("Switch failed: " + error.GetType().Name);
                }
            }
            catch (UpdateOwnedByAnotherProcessException) { throw new PortableUpdateBusyException(); }
            catch (Exception stateError)
            {
                store.Log("Could not record switch failure: " + stateError.GetType().Name);
            }
            try
            {
                using var restored = PortableLauncher.StartProcess(Path.Combine(store.VersionPath(current), "Rokat.exe"),
                    arguments, skipOnce: true);
            }
            catch (Exception restoreError)
            {
                throw new IOException("The update and the restart of the previous version failed.", restoreError);
            }
            if (error is PortableUpdateBusyException) throw new PortableUpdateBusyException();
            throw new IOException("The update failed; the previous desktop was restarted.", error);
        }
    }

    private static void WaitForDesktop(int pid, string executable)
    {
        if (pid <= 0 || pid == Environment.ProcessId) throw new ArgumentOutOfRangeException(nameof(pid));
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return; }
        using (process)
        {
            try
            {
                if (process.HasExited) return;
                var actual = process.MainModule?.FileName;
                if (actual is null || !PortableUpdateStore.SamePath(actual, executable))
                    throw new InvalidDataException("The requested process is not the installed desktop.");
                if (!process.WaitForExit(300_000)) throw new PortableUpdateBusyException();
            }
            catch (InvalidOperationException) when (process.HasExited) { }
            catch (Win32Exception error) { throw new IOException("Cannot inspect the requesting desktop.", error); }
        }
    }
}

/// <summary>A failed automatic installation needs an explicit user retry.</summary>
public sealed class PortableUpdateRetryRequiredException() : IOException("The previous installation attempt failed.");

/// <summary>There is not enough free space for the archive and its extracted payload.</summary>
public sealed class PortableUpdateDiskFullException() : IOException("Not enough space for the portable update.");

internal sealed class UpdateOwnedByAnotherProcessException : Exception;
