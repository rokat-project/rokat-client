using System.Reflection;
using System.Security.Cryptography;
using Rokat.Contracts.Updates;

namespace Rokat.PortableUpdate;

/// <summary>Locates a versioned portable installation and acknowledges its first startup.</summary>
public static class PortableUpdateEnvironment
{
    internal const string RootVariable = "ROKAT_UPDATE_ROOT";
    internal const string TokenVariable = "ROKAT_UPDATE_TOKEN";
    internal const string SkipVariable = "ROKAT_UPDATE_SKIP_ONCE";
    internal const string RestoreFailedVariable = "ROKAT_RESTORE_FAILED";
    private static string? _ownInstanceLease;
    private static bool _skipRequested;

    /// <summary>Returns the portable root when this executable belongs to a versioned installation.</summary>
    public static string? TryGetRoot()
    {
        var directory = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        if (directory.Parent is not { Name: "versions", Parent: { } root } ||
            !PortableUpdateStore.IsVersion(directory.Name) ||
            !File.Exists(Path.Combine(root.FullName, ".rokat-update", "state.json")) ||
            !File.Exists(Path.Combine(root.FullName, "Rokat.exe"))) return null;
        return root.FullName;
    }

    /// <summary>Returns the stable executable used by shortcuts and URI handlers.</summary>
    public static string? GetLaunchPath() =>
        TryGetRoot() is { } root ? Path.Combine(root, "Rokat.exe") : null;

    /// <summary>Reads local update results and checks for the files needed to offer offline recovery.</summary>
    public static PortableUpdateStatus GetStatus(string root)
    {
        var store = new PortableUpdateStore(root);
        var state = store.ReadState();
        // A ready file alone is not proof of completion; the supervisor must have committed Current.
        var confirmed = state.Pending is null && state.FailedVersion is null &&
                        state.SuccessfulVersion == state.Current &&
                        Guid.TryParseExact(state.SuccessfulUpdateId, "N", out _);
        var previous = state.Previous;
        if (state.Pending is not null || previous is null || !SemanticVersion.IsBelow(previous, state.Current) ||
            !File.Exists(store.LeasePath(previous)) || !File.Exists(store.ReceiptPath(previous)) ||
            !File.Exists(Path.Combine(store.VersionPath(previous), "Rokat.exe")) ||
            !File.Exists(Path.Combine(store.VersionPath(previous), "Rokat.Updater.exe")))
            previous = null;
        return new PortableUpdateStatus(state.StagedVersion, state.FailedVersion,
            confirmed ? state.SuccessfulVersion : null, confirmed ? state.SuccessfulUpdateId : null, state.Pending, previous,
            state.Pending is null && state.FailedVersion is not null ? state.WasManualRestore : null);
    }

    /// <summary>Checks the selected backup before the desktop gives up its running session.</summary>
    public static void VerifyPrevious(string root, string version, string? dataDirectory, CancellationToken token)
    {
        var store = new PortableUpdateStore(root);
        using var operation = store.Lock(TimeSpan.FromSeconds(1));
        var state = store.ReadState();
        if (state.Pending is not null || state.Previous != version || !SemanticVersion.IsBelow(version, state.Current))
            throw new InvalidDataException("The selected backup is no longer available.");
        PortableLauncher.VerifyBackup(store, version, dataDirectory, token);
    }

    /// <summary>Keeps this version from being removed while the desktop is running.</summary>
    public static IDisposable? AcquireLease(string? dataDirectory = null)
    {
        if (TryGetRoot() is not { } root) return null;
        var version = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)).Name;
        var store = new PortableUpdateStore(root);
        FileStream? versionLease = null;
        try
        {
            using var operation = store.Lock(TimeSpan.FromSeconds(15));
            versionLease = OpenVersionLease(store, version);
            if (!string.IsNullOrWhiteSpace(dataDirectory))
            {
                try { store.RegisterProfile(dataDirectory); }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
                { store.Log("Profile registration skipped: " + error.GetType().Name); }
            }
            var instances = store.InstanceLeasesPath;
            PortableUpdateStore.RejectLinks(instances);
            Directory.CreateDirectory(instances);
            var path = Path.Combine(instances, Guid.NewGuid().ToString("N") + ".lock");
            var instanceLease = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            _ownInstanceLease = path;
            return new InstanceLease(versionLease, instanceLease, path);
        }
        catch (Exception error) when (error is UnauthorizedAccessException ||
            error is IOException io && PortableUpdateStore.IsWriteProtected(io))
        {
            // Read-only installations can still run. The version lease prevents an updater from switching.
            versionLease ??= OpenVersionLease(store, version);
            return versionLease;
        }
        catch
        {
            versionLease?.Dispose();
            throw;
        }
    }

    /// <summary>Checks for other running desktops in this installation, excluding this process.</summary>
    public static bool HasOtherInstances(string root)
    {
        try
        {
            var store = new PortableUpdateStore(root);
            return store.HasLiveInstances(_ownInstanceLease);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Consumes the fallback signal that suppresses one automatic apply attempt.</summary>
    public static bool ConsumeSkipOnce()
    {
        var skip = Environment.GetEnvironmentVariable(SkipVariable) == "1";
        _skipRequested = skip;
        Environment.SetEnvironmentVariable(SkipVariable, null);
        return skip;
    }

    /// <summary>Reports a failed manual recovery only to the desktop reopened by its helper.</summary>
    public static bool ConsumeRestoreFailure()
    {
        var failed = Environment.GetEnvironmentVariable(RestoreFailedVariable) == "1";
        Environment.SetEnvironmentVariable(RestoreFailedVariable, null);
        return failed;
    }

    /// <summary>Returns the SHA-256 fingerprints of the release keys embedded in an executable.</summary>
    public static string[] GetReleaseKeyIds(Assembly assembly)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var encoded in ReleaseManifestVerifier.EmbeddedKeys(assembly))
        {
            var bytes = Convert.FromBase64String(encoded);
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(bytes, out var consumed);
            if (consumed != bytes.Length || rsa.KeySize < 3072)
                throw new InvalidDataException("Invalid embedded release key.");
            ids.Add(Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }
        return [.. ids.Order(StringComparer.Ordinal)];
    }

    private static FileStream OpenVersionLease(PortableUpdateStore store, string version)
    {
        var path = store.LeasePath(version);
        PortableUpdateStore.RejectLinks(path);
        var lease = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var state = store.ReadState();
            var token = Environment.GetEnvironmentVariable(TokenVariable);
            var recovery = (_skipRequested || Environment.GetEnvironmentVariable(SkipVariable) == "1") &&
                           state.Current == version;
            if (!recovery && (state.Pending is null ? state.Current != version :
                state.Pending != version || token is null || state.AttemptToken != token))
                throw new IOException("This portable version is no longer active.");
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private sealed class InstanceLease(FileStream version, FileStream instance, string path) : IDisposable
    {
        public void Dispose()
        {
            instance.Dispose();
            version.Dispose();
            Interlocked.CompareExchange(ref _ownInstanceLease, null, path);
            try { File.Delete(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Confirms this trial with bounded retries without blocking the desktop dispatcher.</summary>
    public static Task MarkReadyAsync(CancellationToken cancellationToken)
    {
        var token = Environment.GetEnvironmentVariable(TokenVariable);
        var root = Environment.GetEnvironmentVariable(RootVariable);
        // Consume once so a child process cannot inherit the attempt during a retry.
        Environment.SetEnvironmentVariable(TokenVariable, null);
        Environment.SetEnvironmentVariable(RootVariable, null);
        if (root is null || token is null || !Guid.TryParseExact(token, "N", out _))
            return Task.CompletedTask;

        return Task.Run(() => RetryReadyAsync(() =>
        {
            if (TryGetRoot() is not { } actualRoot || !PortableUpdateStore.SamePath(root, actualRoot)) return;
            var version = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)).Name;
            WriteReadyAcknowledgement(new PortableUpdateStore(actualRoot), token, version);
        }, Task.Delay, cancellationToken), cancellationToken);
    }

    internal static async Task RetryReadyAsync(Action confirm, Func<TimeSpan, CancellationToken, Task> delay,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                confirm();
                return;
            }
            catch (Exception error) when (attempt < 4 && error is IOException or UnauthorizedAccessException)
            {
                await delay(TimeSpan.FromSeconds(1 << attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal static void WriteReadyAcknowledgement(PortableUpdateStore store, string token, string currentVersion)
    {
        var state = store.ReadState();
        if (state.AttemptToken != token || state.Pending != currentVersion)
            return;

        // The supervisor treats the file's existence as success, so publish only after flushing.
        PortableUpdateStore.WriteAtomic(store.ReadyPath(token), []);
    }
}

/// <summary>Describes the portable updater's local state.</summary>
public sealed record PortableUpdateStatus(string? StagedVersion, string? FailedVersion,
    string? SuccessfulVersion = null, string? SuccessfulUpdateId = null, string? PendingVersion = null,
    string? PreviousVersion = null, bool? WasManualRestore = null);
