using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rokat.PortableUpdate;

/// <summary>Owns the on-disk state and the exclusive lock for a portable installation.</summary>
internal sealed class PortableUpdateStore
{
    private static readonly Regex VersionPattern = new(
        @"\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public PortableUpdateStore(string root)
    {
        Root = Path.GetFullPath(root);
        Metadata = Path.Combine(Root, ".rokat-update");
        RejectLinks(Root);
        RejectLinks(Metadata);
    }

    public string Root { get; }
    public string Metadata { get; }
    private string StatePath => Path.Combine(Metadata, "state.json");
    public string InstanceLeasesPath => Path.Combine(Metadata, "leases", "instances");
    public string VersionPath(string version) => Path.Combine(Root, "versions", CheckedVersion(version));
    public string StagePath(string version) => Path.Combine(Metadata, "staged", CheckedVersion(version));
    public string ReceiptPath(string version) => Path.Combine(Metadata, "receipts", CheckedVersion(version) + ".json");
    public string LeasePath(string version) => Path.Combine(Metadata, "leases", CheckedVersion(version) + ".lock");
    public string ReadyPath(string token) => Guid.TryParseExact(token, "N", out _)
        ? Path.Combine(Metadata, "ready-" + token)
        : throw new InvalidDataException("Invalid update token.");

    public static bool IsVersion(string? value) => value is { Length: > 0 and <= 100 } && VersionPattern.IsMatch(value);
    private static string CheckedVersion(string version) => IsVersion(version)
        ? version : throw new InvalidDataException("Invalid portable version.");

    public static bool SamePath(string first, string second) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.OrdinalIgnoreCase);

    public PortableUpdateState ReadState()
    {
        RejectLinks(StatePath);
        using var stream = new FileStream(StatePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        PortableUpdateState state;
        try
        {
            state = JsonSerializer.Deserialize(stream, PortableUpdateJson.Default.PortableUpdateState)
                    ?? throw new InvalidDataException("Missing portable update state.");
        }
        catch (JsonException error) { throw new InvalidDataException("Invalid portable update state.", error); }
        if (state.Format != 1 || !IsVersion(state.Current) ||
            state.Previous is not null && !IsVersion(state.Previous) ||
            state.Pending is not null && !IsVersion(state.Pending) ||
            state.StagedVersion is not null && !IsVersion(state.StagedVersion) ||
            state.FailedVersion is not null && !IsVersion(state.FailedVersion) ||
            state.AttemptToken is not null && !Guid.TryParseExact(state.AttemptToken, "N", out _) ||
            state.PendingDataDirectory is { } profile && (!Path.IsPathFullyQualified(profile) ||
                profile.Contains('\0') || state.Pending is null) ||
            state.Pending is null && (state.AttemptToken is not null || state.AttemptPid is not null || state.AttemptStartTicks is not null) ||
            state.AttemptPid is <= 0 ||
            state.AttemptStartTicks is { } ticks && (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks) ||
            state.Pending is not null && (state.Pending != state.StagedVersion || state.Pending == state.Current))
            throw new InvalidDataException("Invalid portable update state.");
        return state;
    }

    public void WriteState(PortableUpdateState state) =>
        WriteAtomic(StatePath, JsonSerializer.SerializeToUtf8Bytes(state, PortableUpdateJson.Default.PortableUpdateState));

    /// <summary>Keeps the last working pair, remembers the failed version and retires only its owned staging files.</summary>
    public void RecordFailure(PortableUpdateState state)
    {
        var failed = state.Pending ?? state.StagedVersion;
        if (failed is not null)
        {
            try
            {
                QueueCleanup("stage", failed);
                QueueCleanup("version", failed);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Log("Failed update cleanup could not be queued: " + error.GetType().Name);
            }
        }
        var restored = state with
        {
            Pending = null,
            PendingManualRestore = null,
            PendingDataDirectory = null,
            AttemptToken = null,
            AttemptPid = null,
            AttemptStartTicks = null,
            StagedVersion = null,
            FailedVersion = failed,
            WasManualRestore = failed is not null ? false : null,
            SuccessfulVersion = null,
            SuccessfulUpdateId = null
        };
        WriteState(restored);
        TryResumeCleanup(restored);
    }

    public PortableUpdateReceipt ReadReceipt(string version)
    {
        var path = ReceiptPath(version);
        RejectLinks(path);
        using var stream = File.OpenRead(path);
        try
        {
            return JsonSerializer.Deserialize(stream, PortableUpdateJson.Default.PortableUpdateReceipt)
                   ?? throw new InvalidDataException("Missing portable update receipt.");
        }
        catch (JsonException error) { throw new InvalidDataException("Invalid portable update receipt.", error); }
    }

    public void WriteReceipt(string version, PortableUpdateReceipt receipt) => WriteAtomic(ReceiptPath(version),
        JsonSerializer.SerializeToUtf8Bytes(receipt, PortableUpdateJson.Default.PortableUpdateReceipt));

    private string ProfilesPath(string version) => Path.Combine(Metadata, "profiles", CheckedVersion(version) + ".json");

    /// <summary>Remembers only custom directories inside a version, relative to the portable installation.</summary>
    public void RegisterProfile(string dataDirectory)
    {
        var path = Path.GetRelativePath(Path.Combine(Root, "versions"), dataDirectory);
        var separator = path.IndexOf(Path.DirectorySeparatorChar);
        if (separator <= 0 || !IsVersion(path[..separator])) return;
        var version = path[..separator];
        var relative = path[(separator + 1)..];
        var existing = ReadProfiles(version);
        if (existing.Contains(relative, StringComparer.OrdinalIgnoreCase)) return;
        WriteAtomic(ProfilesPath(version), JsonSerializer.SerializeToUtf8Bytes(
            [.. existing, relative], PortableUpdateJson.Default.StringArray));
    }

    private string[] ReadProfiles(string version)
    {
        var path = ProfilesPath(version);
        RejectLinks(path);
        if (!File.Exists(path)) return [];
        using var stream = File.OpenRead(path);
        try
        {
            var profiles = JsonSerializer.Deserialize(stream, PortableUpdateJson.Default.StringArray);
            if (profiles is null || profiles.Any(item => string.IsNullOrWhiteSpace(item) ||
                Path.IsPathRooted(item) || item.Contains('\0')))
                throw new InvalidDataException("Invalid portable profile paths.");
            return profiles;
        }
        catch (JsonException error) { throw new InvalidDataException("Invalid portable profile paths.", error); }
    }

    public IEnumerable<string> ProfilesFor(string version, string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested)) yield return requested;
        var root = VersionPath(version);
        foreach (var relative in ReadProfiles(version)) yield return Path.Combine(root, relative);
    }

    private void ForgetProfiles(string version)
    {
        var path = ProfilesPath(version);
        RejectLinks(path);
        if (File.Exists(path)) File.Delete(path);
    }

    public FileStream Lock(TimeSpan timeout)
    {
        RejectLinks(Metadata);
        var path = Path.Combine(Metadata, "operation.lock");
        RejectLinks(path);
        var end = DateTime.UtcNow + timeout;
        do
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error) when (IsSharingViolation(error) && DateTime.UtcNow < end) { Thread.Sleep(100); }
        } while (DateTime.UtcNow < end);
        throw new PortableUpdateBusyException();
    }

    public static bool IsSharingViolation(IOException error) => (error.HResult & 0xffff) is 11 or 32 or 33;
    public static bool IsWriteProtected(IOException error) => (error.HResult & 0xffff) == 19;

    public FileStream OpenSharedLease(string version)
    {
        var path = LeasePath(version);
        RejectLinks(path);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    // Queue before changing state. A task is executed only once its version is no longer protected by state.
    public void QueueCleanup(string kind, string version)
    {
        if (kind is not ("stage" or "version")) throw new ArgumentOutOfRangeException(nameof(kind));
        var directory = Path.Combine(Metadata, "cleanup", kind);
        RejectLinks(directory);
        WriteAtomic(Path.Combine(directory, CheckedVersion(version) + ".task"), []);
    }

    public void ResumeCleanup(PortableUpdateState state)
    {
        PortableStagingArea.Resume(this);
        foreach (var kind in new[] { "stage", "version" })
        {
            var directory = Path.Combine(Metadata, "cleanup", kind);
            RejectLinks(directory);
            if (!Directory.Exists(directory)) continue;
            foreach (var task in Directory.EnumerateFiles(directory, "*.task", SearchOption.TopDirectoryOnly))
            {
                var version = Path.GetFileNameWithoutExtension(task);
                if (!IsVersion(version)) continue;
                RejectLinks(task);
                var protectedVersion = version == state.Current || version == state.Previous ||
                                       version == state.Pending || version == state.StagedVersion;
                var protectedStage = version == state.Pending || version == state.StagedVersion;
                if (kind == "version" ? protectedVersion : protectedStage) continue;
                try
                {
                    if (kind == "stage") RemoveStage(version);
                    else if (!RemoveVersionOwnedFiles(version)) continue;
                    File.Delete(task);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                { Log("Cleanup deferred: " + error.GetType().Name); }
            }
        }
    }

    public void TryResumeCleanup(PortableUpdateState state)
    {
        try { ResumeCleanup(state); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        { Log("Cleanup deferred: " + error.GetType().Name); }
    }

    public void EnsureMetadataDirectories()
    {
        foreach (var directory in new[] { "staged", "receipts", "leases" })
        {
            var path = Path.Combine(Metadata, directory);
            RejectLinks(path);
            Directory.CreateDirectory(path);
        }
        RejectLinks(Path.Combine(Root, "versions"));
    }

    public void EnsureLease(string version)
    {
        var path = LeasePath(version);
        RejectLinks(path);
        if (File.Exists(path)) return;
        using var lease = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
    }

    /// <summary>Repair only files attributed to this exact package, keeping profiles at their original paths.</summary>
    public void RepairVersion(string version, string payload, PortableUpdateReceipt receipt, string? dataDirectory)
    {
        var target = VersionPath(version);
        var leasePath = LeasePath(version);
        RejectLinks(target);
        RejectLinks(leasePath);
        using var lease = new FileStream(leasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var owned = PortablePackage.ValidateReceipt(ReadReceipt(version));
        if (owned.Count != receipt.Files.Length || receipt.Files.Any(file =>
                !owned.TryGetValue(file.Path, out var hash) || !hash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("A different release owns the existing installation files.");
        PortablePackage.VerifyLayout(target, receipt, ProfilesFor(version, dataDirectory));
        var quarantine = Path.Combine(Metadata, "quarantine", CheckedVersion(version) + "--" + Guid.NewGuid().ToString("N"));
        foreach (var file in receipt.Files)
        {
            var destination = PortablePackage.ResolveFile(target, file.Path);
            RejectLinks(destination);
            if (File.Exists(destination))
            {
                string hash;
                using (var stream = File.OpenRead(destination))
                    hash = Convert.ToHexString(SHA256.HashData(stream));
                if (hash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase)) continue;
                var damaged = PortablePackage.ResolveFile(quarantine, file.Path);
                RejectLinks(damaged);
                Directory.CreateDirectory(Path.GetDirectoryName(damaged)!);
                File.Move(destination, damaged);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            var source = PortablePackage.ResolveFile(payload, file.Path);
            RejectLinks(source);
            File.Move(source, destination);
        }
        PortablePackage.VerifyFiles(target, receipt, ProfilesFor(version, dataDirectory));
    }

    /// <summary>Checks instance leases and removes only abandoned, correctly named lease files.</summary>
    public bool HasLiveInstances(string? except)
    {
        RejectLinks(InstanceLeasesPath);
        if (!Directory.Exists(InstanceLeasesPath)) return false;
        foreach (var path in Directory.EnumerateFiles(InstanceLeasesPath, "*.lock", SearchOption.TopDirectoryOnly))
        {
            if (except is not null && SamePath(path, except)) continue;
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _)) continue;
            RejectLinks(path);
            try
            {
                using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return true; }
        }
        return false;
    }

    /// <summary>Excludes every running desktop, including read-only installations without instance markers.</summary>
    public List<FileStream> LockAllVersionLeases()
    {
        var directory = Path.Combine(Metadata, "leases");
        RejectLinks(directory);
        var leases = new List<FileStream>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(directory, "*.lock", SearchOption.TopDirectoryOnly))
            {
                if (!IsVersion(Path.GetFileNameWithoutExtension(path))) continue;
                RejectLinks(path);
                leases.Add(new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
            }
            return leases;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            foreach (var lease in leases) lease.Dispose();
            throw new PortableUpdateBusyException();
        }
        catch
        {
            foreach (var lease in leases) lease.Dispose();
            throw;
        }
    }

    // Remove only matching supplied files. A crash can leave a subset, which is safe to resume.
    public bool RemoveVersionOwnedFiles(string version)
    {
        var directory = VersionPath(version);
        var leasePath = LeasePath(version);
        if (!Directory.Exists(directory))
        {
            ForgetProfiles(version);
            var receiptPath = ReceiptPath(version);
            RejectLinks(receiptPath);
            File.Delete(receiptPath);
            RejectLinks(leasePath);
            File.Delete(leasePath);
            return true;
        }
        if (!File.Exists(ReceiptPath(version)) || !File.Exists(leasePath)) return false;
        RejectLinks(directory);
        RejectLinks(leasePath);
        using (new FileStream(leasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var receipt = ReadReceipt(version);
            PortablePackage.ValidateReceipt(receipt);
            var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in receipt.Files)
            {
                var path = PortablePackage.ResolveFile(directory, file.Path);
                try
                {
                    RejectLinks(path);
                    if (File.Exists(path))
                    {
                        string hash;
                        using (var stream = File.OpenRead(path))
                            hash = Convert.ToHexString(SHA256.HashData(stream));
                        if (!hash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase)) continue;
                        File.Delete(path);
                    }
                }
                catch (InvalidDataException) { continue; } // Preserve links and their targets.
                for (var parent = Path.GetDirectoryName(path); parent is not null && !SamePath(parent, directory);
                     parent = Path.GetDirectoryName(parent)) parents.Add(parent);
            }
            // Only directories implied by the receipt are ours, even if a user's directory is empty.
            foreach (var child in parents.OrderByDescending(path => path.Length))
            {
                try { RejectLinks(child); Directory.Delete(child, recursive: false); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
            }
            try { Directory.Delete(directory, recursive: false); }
            catch (IOException) { return false; } // Keep unknown or modified files and the receipt for a later retry.
            ForgetProfiles(version);
            File.Delete(ReceiptPath(version));
        }
        File.Delete(leasePath);
        return true;
    }

    public void RemoveStage(string version)
    {
        var stage = StagePath(version);
        RejectLinks(stage);
        if (!Directory.Exists(stage)) return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(stage))
        {
            RejectLinks(entry);
            if (Directory.Exists(entry) || Path.GetFileName(entry) is not ("package.zip" or "manifest.json"))
                throw new InvalidDataException("Unexpected file in update staging directory.");
        }
        File.Delete(Path.Combine(stage, "package.zip"));
        File.Delete(Path.Combine(stage, "manifest.json"));
        Directory.Delete(stage, recursive: false);
    }

    public void Log(string message)
    {
        try
        {
            var path = Path.Combine(Metadata, "update.log");
            RejectLinks(path);
            if (File.Exists(path) && new FileInfo(path).Length >= 1024 * 1024) return;
            File.AppendAllText(path, DateTimeOffset.UtcNow.ToString("O") + " " + message + Environment.NewLine);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { }
    }

    public static void WriteAtomic(string path, byte[] bytes)
    {
        RejectLinks(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            for (var attempt = 0; ; attempt++)
            {
                try { File.Move(temporary, path, overwrite: true); break; }
                catch (Exception error) when (attempt < 20 && error is IOException or UnauthorizedAccessException)
                { Thread.Sleep(50); }
            }
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    // Reject junctions and symbolic links, including dangling links, before accessing managed paths.
    public static void RejectLinks(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Portable update paths cannot contain links.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
}

/// <summary>Another operation currently owns the portable installation lock.</summary>
public sealed class PortableUpdateBusyException() : IOException("Another portable update is in progress.");
