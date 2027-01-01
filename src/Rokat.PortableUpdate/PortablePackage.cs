using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Rokat.Contracts.Updates;

namespace Rokat.PortableUpdate;

/// <summary>Verifies signed client archives and safely extracts the versioned payload.</summary>
internal static class PortablePackage
{
    private const long MaximumArchiveBytes = 8L * 1024 * 1024 * 1024;
    private const long MaximumExpandedBytes = 16L * 1024 * 1024 * 1024;
    private const int MaximumEntries = 100_000;

    public static string VerifyManifest(string manifestPath, string packagePath, IEnumerable<string> keys)
    {
        var manifestFile = new FileInfo(manifestPath);
        if (!manifestFile.Exists || manifestFile.Length is <= 0 or > 1024 * 1024)
            throw new InvalidDataException("Invalid update manifest size.");
        var manifest = ReleaseManifestVerifier.Verify(File.ReadAllBytes(manifestPath), "rokat-client", keys, DateTimeOffset.UtcNow);
        if (!PortableUpdateStore.IsVersion(manifest.Version) || manifest.Assets.Length != 1)
            throw new InvalidDataException("Invalid client release.");
        var asset = manifest.Assets[0];
        if (asset.Kind != "client" || !string.Equals(asset.Name, Path.GetFileName(packagePath), StringComparison.Ordinal) ||
            asset.Size is <= 0 or > MaximumArchiveBytes)
            throw new InvalidDataException("Invalid client release asset.");
        VerifyArchiveHash(packagePath, asset.Size, asset.Sha256);
        return manifest.Version;
    }

    public static void VerifyStoredPackage(string manifestPath, string packagePath, string? originalName,
        string version, IEnumerable<string> keys)
    {
        var manifestFile = new FileInfo(manifestPath);
        if (!manifestFile.Exists || manifestFile.Length is <= 0 or > 1024 * 1024)
            throw new InvalidDataException("Invalid update manifest size.");
        var manifest = ReleaseManifestVerifier.Verify(File.ReadAllBytes(manifestPath), "rokat-client", keys, DateTimeOffset.UtcNow);
        if (manifest.Version != version || manifest.Assets.Length != 1 ||
            manifest.Assets[0].Kind != "client" || originalName is not null && manifest.Assets[0].Name != originalName ||
            manifest.Assets[0].Size is <= 0 or > MaximumArchiveBytes)
            throw new InvalidDataException("Invalid stored client release.");
        VerifyArchiveHash(packagePath, manifest.Assets[0].Size, manifest.Assets[0].Sha256);
    }

    private static void VerifyArchiveHash(string path, long size, string expected)
    {
        PortableUpdateStore.RejectLinks(path);
        using var stream = File.OpenRead(path);
        if (stream.Length != size || !Convert.ToHexString(SHA256.HashData(stream)).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Client archive size or hash does not match the signed release.");
    }

    public static long RequiredSpace(string package, string version)
    {
        using var archive = ZipFile.OpenRead(package);
        if (archive.Entries.Count > MaximumEntries) throw new InvalidDataException("Too many archive entries.");
        var prefix = "Rokat/versions/" + version + "/";
        long expanded = 0;
        long payload = 0;
        foreach (var entry in archive.Entries)
        {
            expanded = checked(expanded + entry.Length);
            if (expanded > MaximumExpandedBytes) throw new InvalidDataException("Expanded archive is too large.");
            if (entry.FullName.StartsWith(prefix, StringComparison.Ordinal)) payload = checked(payload + entry.Length);
        }
        return checked(new FileInfo(package).Length + payload + 64L * 1024 * 1024);
    }

    public static void ValidateStaged(PortableUpdateStore store, string version, IEnumerable<string> keys,
        string? dataDirectory = null)
    {
        var stage = store.StagePath(version);
        var package = Path.Combine(stage, "package.zip");
        VerifyStoredPackage(Path.Combine(stage, "manifest.json"), package, null, version, keys);
        VerifyFiles(store.VersionPath(version), ReadPayload(package, version), store.ProfilesFor(version, dataDirectory));
    }

    /// <summary>Reads hashes from a verified archive, optionally extracting only its application payload.</summary>
    public static PortableUpdateReceipt ReadPayload(string packagePath, string version, string? destination = null)
    {
        if (!PortableUpdateStore.IsVersion(version)) throw new InvalidDataException("Invalid client version.");
        PortableUpdateStore.RejectLinks(packagePath);
        using var archive = ZipFile.OpenRead(packagePath);
        if (archive.Entries.Count > MaximumEntries) throw new InvalidDataException("Too many archive entries.");
        var prefix = "Rokat/versions/" + version + "/";
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<PortableUpdateFile>();
        var buffer = new byte[128 * 1024];
        long expanded = 0;
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName;
            var directory = name.EndsWith('/');
            var normalized = directory ? name[..^1] : name;
            ValidateRelativePath(normalized);
            if (!names.Add(normalized)) throw new InvalidDataException("Duplicate archive entry.");
            var unixType = (entry.ExternalAttributes >> 16) & 0xf000;
            if ((entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                unixType is not (0 or 0x4000 or 0x8000) ||
                unixType == 0x4000 && !directory || unixType == 0x8000 && directory)
                throw new InvalidDataException("Archive contains a link or unsupported file type.");
            expanded = checked(expanded + entry.Length);
            if (expanded > MaximumExpandedBytes) throw new InvalidDataException("Expanded archive is too large.");
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || directory) continue;

            var relative = name[prefix.Length..];
            ValidateRelativePath(relative);
            var outputPath = destination is null ? null : ResolveFile(destination, relative);
            if (outputPath is not null)
            {
                PortableUpdateStore.RejectLinks(outputPath);
                Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            }
            using var input = entry.Open();
            using var output = outputPath is null ? null : new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long written = 0;
            int count;
            while ((count = input.Read(buffer)) != 0)
            {
                written = checked(written + count);
                if (written > entry.Length) throw new InvalidDataException("Archive entry exceeds its declared size.");
                hash.AppendData(buffer, 0, count);
                output?.Write(buffer, 0, count);
            }
            if (written != entry.Length) throw new InvalidDataException("Archive entry size mismatch.");
            files.Add(new PortableUpdateFile(relative, Convert.ToHexString(hash.GetHashAndReset())));
        }
        if (archive.GetEntry("Rokat/Rokat.exe") is not { Length: > 0 } ||
            archive.GetEntry($"Rokat/.rokat-update/leases/{version}.lock") is not { Length: 0 } ||
            archive.GetEntry(prefix + "Rokat.exe") is not { Length: > 0 } ||
            archive.GetEntry(prefix + "Rokat.Updater.exe") is not { Length: > 0 })
            throw new InvalidDataException("The portable release is incomplete.");
        var initial = ReadMetadata(archive, "state.json", 16384, PortableUpdateJson.Default.PortableUpdateState);
        if (initial != new PortableUpdateState(1, version))
            throw new InvalidDataException("The portable release is not a clean installation of the signed version.");
        var receipt = ReadMetadata(archive, $"receipts/{version}.json", 8 * 1024 * 1024,
            PortableUpdateJson.Default.PortableUpdateReceipt);
        var expected = ValidateReceipt(receipt);
        if (expected.Count != files.Count || files.Any(file => !expected.TryGetValue(file.Path, out var hash) ||
            !file.Sha256.Equals(hash, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The portable release does not match its file list.");
        return new PortableUpdateReceipt([.. files.OrderBy(file => file.Path, StringComparer.Ordinal)]);
    }

    private static T ReadMetadata<T>(ZipArchive archive, string name, int maximumBytes, JsonTypeInfo<T> type)
        where T : class
    {
        var entry = archive.GetEntry("Rokat/.rokat-update/" + name);
        if (entry is null || entry.Length <= 0 || entry.Length > maximumBytes)
            throw new InvalidDataException("Invalid portable release metadata size.");
        var bytes = new byte[checked((int)entry.Length)];
        using var stream = entry.Open();
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Unexpected release metadata length.");
        try { return JsonSerializer.Deserialize(bytes, type) ?? throw new InvalidDataException("Empty release metadata."); }
        catch (JsonException error) { throw new InvalidDataException("Invalid release metadata.", error); }
    }

    public static void VerifyFiles(string directory, PortableUpdateReceipt receipt, IEnumerable<string>? dataDirectories = null,
        CancellationToken token = default)
    {
        VerifyLayout(directory, receipt, dataDirectories ?? []);
        foreach (var file in receipt.Files)
        {
            token.ThrowIfCancellationRequested();
            var path = ResolveFile(directory, file.Path);
            PortableUpdateStore.RejectLinks(path);
            if (!File.Exists(path)) throw new InvalidDataException("Incomplete portable installation.");
            using var stream = File.OpenRead(path);
            if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Modified file in portable installation.");
        }
    }

    /// <summary>Allows missing package files for repair, never additional binaries or unexpected directories.</summary>
    public static void VerifyLayout(string directory, PortableUpdateReceipt receipt, IEnumerable<string> dataDirectories)
    {
        PortableUpdateStore.RejectLinks(directory);
        if (!Directory.Exists(directory)) throw new InvalidDataException("Missing portable installation.");
        var expected = ValidateReceipt(receipt);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in receipt.Files)
        {
            var index = file.Path.LastIndexOf('/');
            while (index > 0)
            {
                directories.Add(file.Path[..index]);
                index = file.Path.LastIndexOf('/', index - 1);
            }
        }
        // A separate custom profile can outlive a version. Never exempt a package directory like libs.
        var profiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dataDirectory in dataDirectories)
        {
            var relative = Path.GetRelativePath(directory, Path.GetFullPath(dataDirectory)).Replace('\\', '/').TrimEnd('/');
            var first = relative.Split('/')[0];
            if (first is not ("" or "." or "..") && !Path.IsPathRooted(relative) &&
                !directories.Contains(first) && !expected.ContainsKey(first))
                profiles.Add(relative);
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.TryPop(out var parent))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(parent))
            {
                PortableUpdateStore.RejectLinks(path);
                var relative = Path.GetRelativePath(directory, path).Replace('\\', '/');
                if (Directory.Exists(path))
                {
                    if (profiles.Contains(relative)) continue;
                    if (!directories.Contains(relative) &&
                        !profiles.Any(profile => profile.StartsWith(relative + "/", StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("Unexpected directory in portable installation.");
                    pending.Push(path);
                    continue;
                }
                if (!expected.ContainsKey(relative) || !seen.Add(relative))
                    throw new InvalidDataException("Unexpected file in portable installation.");
            }
        }
    }

    public static Dictionary<string, string> ValidateReceipt(PortableUpdateReceipt receipt)
    {
        if (receipt.Files is null || receipt.Files.Length is <= 0 or > MaximumEntries)
            throw new InvalidDataException("Invalid portable installation receipt.");
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in receipt.Files)
        {
            if (file is not { Sha256: { } digest })
                throw new InvalidDataException("Invalid portable installation receipt.");
            ValidateRelativePath(file.Path);
            if (digest.Length != 64 || !digest.All(Uri.IsHexDigit) || !expected.TryAdd(file.Path, digest))
                throw new InvalidDataException("Invalid portable installation receipt.");
        }
        return expected;
    }

    public static string ResolveFile(string root, string relative)
    {
        ValidateRelativePath(relative);
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        return !path.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)
            ? throw new InvalidDataException("Archive entry escapes the installation.")
            : path;
    }

    private static void ValidateRelativePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 2048 || path.Contains('\\') || path.StartsWith('/'))
            throw new InvalidDataException("Invalid relative file path.");
        foreach (var part in path.Split('/'))
        {
            if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(character => character < 32 || "<>:\"|?*".Contains(character)))
                throw new InvalidDataException("Invalid relative file path.");
            var stem = part.Split('.')[0].ToUpperInvariant();
            if (stem is "CON" or "PRN" or "AUX" or "NUL" ||
                stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                stem[3] is >= '1' and <= '9')
                throw new InvalidDataException("Reserved Windows file name.");
        }
    }
}
