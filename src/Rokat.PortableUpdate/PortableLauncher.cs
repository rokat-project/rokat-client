using System.ComponentModel;
using System.Diagnostics;
using Rokat.Contracts.Updates;

namespace Rokat.PortableUpdate;

/// <summary>Starts the current portable version and supervises the first launch after a switch.</summary>
public static class PortableLauncher
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Records a launcher failure without following links in the installation.</summary>
    public static void LogFailure(string root, Exception error)
    {
        try { new PortableUpdateStore(root).Log("Launcher failed: " + error.GetType().Name + ": " + error.Message); }
        catch (Exception logError) when (logError is IOException or InvalidDataException or UnauthorizedAccessException) { }
    }

    /// <summary>The stable entry point always delegates a switch to the last confirmed release, including its trusted keys.</summary>
    public static string? Run(string root, IReadOnlyList<string> arguments)
    {
        var store = new PortableUpdateStore(root);
        var restoreRequested = arguments is ["--restore-previous", ..];
        FileStream operation;
        try { operation = store.Lock(TimeSpan.FromSeconds(15)); }
        catch (Exception error) when (error is UnauthorizedAccessException ||
            error is IOException io && PortableUpdateStore.IsWriteProtected(io))
        {
            return restoreRequested
                ? throw new UnauthorizedAccessException("Restoring a backup requires write access.")
                : StartReadOnly(store, arguments);
        }

        Process? supervisor = null;
        using (operation)
        {
            var state = store.ReadState();
            store.TryResumeCleanup(state);
            if (restoreRequested)
            {
                state = PrepareRecovery(store, state, arguments, manual: true);
                arguments = (string[])[.. arguments.Skip(1)];
            }
            else if (state.Pending is null)
            {
                try
                {
                    using var desktop = StartDesktop(store, state.Current, arguments);
                    return null;
                }
                catch (Exception error) when (state.Previous is not null &&
                    error is FileNotFoundException or DirectoryNotFoundException or Win32Exception { NativeErrorCode: 193 })
                {
                    store.Log("Current executable missing or invalid. Checking the previous release.");
                    state = PrepareRecovery(store, state, arguments, manual: false);
                }
            }

            if (state.Pending != state.Previous)
            {
                try
                {
                    // Never obtain keys or the supervisor from the unconfirmed candidate.
                    supervisor = StartProcess(Path.Combine(store.VersionPath(state.Current), "Rokat.Updater.exe"),
                        ["supervise", "--root", store.Root, "--", .. arguments], createNoWindow: true);
                }
                catch (Exception error) when (state.AttemptToken is null &&
                    error is IOException or UnauthorizedAccessException or InvalidDataException or Win32Exception)
                {
                    store.Log("Could not start the installed updater: " + error.GetType().Name);
                    Restore(store, state, arguments);
                    return null;
                }
            }
        }
        // A broken current installation may have lost its updater too. An offline recovery
        // uses the retained receipt and can only run the last confirmed predecessor.
        if (supervisor is null) return Supervise(root, arguments, []);
        using (supervisor)
        {
            supervisor.WaitForExit();
            return supervisor.ExitCode == 0 ? null : "The update supervisor failed.";
        }
    }

    internal static string? ProfilePath(IReadOnlyList<string> arguments)
    {
        for (var index = 0; index + 1 < arguments.Count; index++)
            if (arguments[index] == "--data-directory")
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(arguments[index + 1]));
        return null;
    }

    /// <summary>Resume the requesting profile even if a different shortcut restarted an interrupted switch.</summary>
    internal static IReadOnlyList<string> TrialArguments(PortableUpdateState state, IReadOnlyList<string> arguments)
    {
        var saved = state.PendingDataDirectory;
        if (string.Equals(saved, ProfilePath(arguments), StringComparison.OrdinalIgnoreCase)) return arguments;
        // Never send another profile's connection link to the trial.
        return saved is null ? [] : ["--data-directory", saved];
    }

    internal static PortableUpdateState PrepareRecovery(PortableUpdateStore store, PortableUpdateState state,
        IReadOnlyList<string> arguments, bool manual)
    {
        if (state.Pending is not null) throw new PortableUpdateBusyException();
        if (state.Previous is not { } previous || !SemanticVersion.IsBelow(previous, state.Current))
            throw new InvalidDataException("There is no previous release to restore.");
        var leases = store.LockAllVersionLeases();
        try
        {
            var profile = ProfilePath(arguments);
            VerifyBackup(store, previous, profile);
            if (state.StagedVersion is { } stage && stage != previous && stage != state.Current)
            {
                store.QueueCleanup("stage", stage);
                store.QueueCleanup("version", stage);
            }
            var recovery = state with
            {
                Pending = previous,
                PendingManualRestore = manual,
                PendingDataDirectory = profile,
                StagedVersion = previous
            };
            store.WriteState(recovery);
            store.Log("Requested offline recovery of " + previous);
            return recovery;
        }
        finally { foreach (var lease in leases) lease.Dispose(); }
    }

    internal static void VerifyBackup(PortableUpdateStore store, string previous, string? dataDirectory,
        CancellationToken token = default)
    {
        var receipt = store.ReadReceipt(previous);
        if (!File.Exists(store.LeasePath(previous)) || receipt.Files is not { Length: > 0 } ||
            receipt.Files.All(file => file?.Path != "Rokat.exe") ||
            receipt.Files.All(file => file?.Path != "Rokat.Updater.exe"))
            throw new InvalidDataException("The backup is incomplete.");
        PortablePackage.VerifyFiles(store.VersionPath(previous), receipt, store.ProfilesFor(previous, dataDirectory), token);
    }

    private static void ValidateTrial(PortableUpdateStore store, PortableUpdateState state, string[] keys)
    {
        if (state.Pending is not { } pending) throw new InvalidDataException("Missing pending version.");
        if (pending == state.Previous) VerifyBackup(store, pending, state.PendingDataDirectory);
        else PortablePackage.ValidateStaged(store, pending, keys, state.PendingDataDirectory);
    }

    /// <summary>Supervises a trial with the current updater's trust set, including any key rotations.</summary>
    public static string? Supervise(string root, IReadOnlyList<string> arguments, IEnumerable<string> trustedKeys) =>
        Supervise(root, arguments, trustedKeys, StartupTimeout);

    // The portable update fixture exercises a hung trial with a shorter timeout.
    internal static string? Supervise(string root, IReadOnlyList<string> arguments,
        IEnumerable<string> trustedKeys, TimeSpan timeout)
    {
        var store = new PortableUpdateStore(root);
        var keys = trustedKeys.ToArray();
        PortableTrialJob? trial = null;
        string? trialVersion = null;
        var forwardActivation = false;
        var disarmed = false;
        try
        {
            while (true)
            {
                using (store.Lock(TimeSpan.FromSeconds(15)))
                {
                    var state = store.ReadState();
                    store.TryResumeCleanup(state);
                    if (state.Pending is null)
                    {
                        if (trial is null) using (StartDesktop(store, state.Current, arguments)) { }
                        else if (state.Current == trialVersion)
                        {
                            trial.Disarm();
                            disarmed = true;
                            if (forwardActivation) ForwardActivation(store, state.Current, arguments);
                        }
                        else trial.Stop();
                        return null;
                    }

                    if (state.AttemptToken is null)
                    {
                        try
                        {
                            ValidateTrial(store, state, keys);
                            var trialArguments = TrialArguments(state, arguments);
                            forwardActivation = arguments.Count != 0 && !ReferenceEquals(trialArguments, arguments);
                            var token = Guid.NewGuid().ToString("N");
                            state = state with { AttemptToken = token, AttemptStartTicks = DateTime.UtcNow.Ticks };
                            store.WriteState(state);
                            trial = PortableTrialJob.Start(Path.Combine(store.VersionPath(state.Pending!), "Rokat.exe"),
                                trialArguments, store.Root, token);
                            trialVersion = state.Pending;
                            state = state with
                            {
                                AttemptPid = trial.Process.Id,
                                AttemptStartTicks = trial.Process.StartTime.ToUniversalTime().Ticks
                            };
                            store.WriteState(state);
                        }
                        catch (Exception error)
                        {
                            trial?.Stop();
                            store.Log("Trial could not start: " + error.GetType().Name);
                            Restore(store, state, arguments);
                            return null;
                        }
                    }
                    else
                    {
                        var token = state.AttemptToken;
                        var alive = IsAttemptAlive(store, state);
                        var elapsed = state.AttemptStartTicks is { } ticks
                            ? DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc) : timeout;
                        var own = trial is not null && state.AttemptPid == trial.Process.Id &&
                                  state.AttemptStartTicks == trial.Process.StartTime.ToUniversalTime().Ticks;

                        if (File.Exists(store.ReadyPath(token)) && alive)
                        {
                            try
                            {
                                ValidateTrial(store, state, keys);
                                if (own) { trial!.Disarm(); disarmed = true; }
                                var installed = state.Pending;
                                if (installed is null) throw new InvalidDataException("Missing pending version.");
                                var recovering = installed == state.Previous;
                                var updated = !recovering && SemanticVersion.IsBelow(state.Current, installed);
                                store.QueueCleanup("stage", installed);
                                if (recovering) store.QueueCleanup("version", state.Current);
                                if (state.Previous is { } previous && previous != state.Current && previous != installed)
                                    store.QueueCleanup("version", previous);
                                var confirmed = state with
                                {
                                    Current = installed,
                                    Previous = recovering ? null : state.Current,
                                    Pending = null,
                                    PendingManualRestore = null,
                                    PendingDataDirectory = null,
                                    AttemptToken = null,
                                    AttemptPid = null,
                                    AttemptStartTicks = null,
                                    StagedVersion = null,
                                    FailedVersion = recovering ? state.Current : null,
                                    WasManualRestore = recovering ? state.PendingManualRestore : null,
                                    // Publish success only with the atomic commit, never with the trial acknowledgement.
                                    SuccessfulVersion = updated ? installed : null,
                                    SuccessfulUpdateId = updated ? token : null
                                };
                                store.WriteState(confirmed);
                                TryDeleteReady(store, token);
                                store.TryResumeCleanup(confirmed);
                                store.Log("Confirmed " + installed);
                                if (trial is null || forwardActivation) ForwardActivation(store, confirmed.Current, arguments);
                                return null;
                            }
                            catch (Exception error)
                            {
                                store.Log("Trial verification failed: " + error.GetType().Name);
                                if (own) { trial!.Stop(); Restore(store, state, arguments); return null; }
                                // Only the supervisor that created the trial may terminate it.
                                if (elapsed < timeout + TimeSpan.FromSeconds(15)) break;
                                return "The update supervisor is still recovering the trial.";
                            }
                        }

                        if (!alive && (state.AttemptPid is not null || elapsed >= timeout))
                        {
                            Restore(store, state, arguments);
                            return null;
                        }

                        if (elapsed >= timeout)
                        {
                            if (own)
                            {
                                trial!.Stop();
                                store.Log("Startup confirmation timed out for " + state.Pending);
                                Restore(store, state, arguments);
                                return null;
                            }
                            // The owning supervisor holds the job and will stop its own trial.
                            if (elapsed >= timeout + TimeSpan.FromSeconds(15))
                                return "The update supervisor is still recovering the trial.";
                        }
                    }
                }
                Thread.Sleep(250);
            }
            return null;
        }
        finally
        {
            if (trial is not null)
            {
                if (!disarmed)
                {
                    // Another launcher may have confirmed while this supervisor was waiting.
                    try
                    {
                        var state = store.ReadState();
                        if (state.Pending is null && state.Current == trialVersion) trial.Disarm();
                    }
                    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
                    { store.Log("Trial disarm failed: " + error.GetType().Name); }
                }
                trial.Dispose();
            }
        }
    }

    private static string? StartReadOnly(PortableUpdateStore store, IReadOnlyList<string> arguments)
    {
        var state = store.ReadState();
        if (state.Pending is not null) throw new UnauthorizedAccessException("The portable update needs write access to recover.");
        using var lease = store.OpenSharedLease(state.Current);
        var checkedState = store.ReadState();
        if (checkedState.Pending is not null || checkedState.Current != state.Current)
            throw new PortableUpdateBusyException();
        using (StartDesktop(store, state.Current, arguments)) { }
        return null;
    }

    private static void Restore(PortableUpdateStore store, PortableUpdateState state, IReadOnlyList<string> arguments)
    {
        if (state.Pending is not null && state.Pending == state.Previous)
        {
            store.WriteState(state with
            {
                Pending = null,
                PendingManualRestore = null,
                PendingDataDirectory = null,
                StagedVersion = null,
                AttemptToken = null,
                AttemptPid = null,
                AttemptStartTicks = null
            });
            if (state.AttemptToken is { } attempt) TryDeleteReady(store, attempt);
            throw new IOException("The backup could not start. Both installations have been preserved.");
        }
        try
        {
            store.RecordFailure(state);
            if (state.AttemptToken is { } token) TryDeleteReady(store, token);
            store.Log("Restored " + state.Current + " after failed startup of " + state.Pending);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        { store.Log("Could not save rollback: " + error.GetType().Name); }
        var restoredArguments = TrialArguments(state, arguments);
        using (StartDesktop(store, state.Current, restoredArguments, skipOnce: true)) { }
        if (arguments.Count != 0 && !ReferenceEquals(restoredArguments, arguments))
            ForwardActivation(store, state.Current, arguments);
    }

    private static void ForwardActivation(PortableUpdateStore store, string version, IReadOnlyList<string> arguments)
    {
        // The switch is already complete. A failed secondary activation must never undo it.
        try { using (StartDesktop(store, version, arguments, skipOnce: true)) { } }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        { store.Log("Additional activation failed: " + error.GetType().Name); }
    }

    internal static Process StartProcess(string executable, IReadOnlyList<string> arguments,
        bool skipOnce = false, bool createNoWindow = false, bool restoreFailed = false)
    {
        PortableUpdateStore.RejectLinks(executable);
        if (!File.Exists(executable)) throw new FileNotFoundException("Portable executable not found.", executable);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Environment.CurrentDirectory,
            CreateNoWindow = createNoWindow
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment.Remove(PortableUpdateEnvironment.RootVariable);
        start.Environment.Remove(PortableUpdateEnvironment.TokenVariable);
        start.Environment.Remove(PortableUpdateEnvironment.SkipVariable);
        start.Environment.Remove(PortableUpdateEnvironment.RestoreFailedVariable);
        if (skipOnce) start.Environment[PortableUpdateEnvironment.SkipVariable] = "1";
        if (restoreFailed) start.Environment[PortableUpdateEnvironment.RestoreFailedVariable] = "1";
        return Process.Start(start) ?? throw new IOException("Cannot start the portable executable.");
    }

    private static Process StartDesktop(PortableUpdateStore store, string version, IReadOnlyList<string> arguments,
        bool skipOnce = false) => StartProcess(Path.Combine(store.VersionPath(version), "Rokat.exe"), arguments, skipOnce: skipOnce);

    private static void TryDeleteReady(PortableUpdateStore store, string token)
    {
        try { File.Delete(store.ReadyPath(token)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { store.Log("Acknowledgement cleanup skipped: " + error.GetType().Name); }
    }

    private static bool IsAttemptAlive(PortableUpdateStore store, PortableUpdateState state)
    {
        if (state.AttemptPid is not { } pid || state.AttemptStartTicks is not { } ticks) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != ticks) return false;
            var actual = process.MainModule?.FileName;
            return actual is null || PortableUpdateStore.SamePath(actual, Path.Combine(store.VersionPath(state.Pending!), "Rokat.exe"));
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (Win32Exception) { return true; }
    }
}
