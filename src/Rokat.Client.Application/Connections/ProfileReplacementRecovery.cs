using System.Globalization;
using System.Text.Json;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Serilog;

namespace Rokat.Client.Application.Connections;

/// <summary>Journals a confirmed profile replacement and rolls back unfinished publication before startup.</summary>
internal static class ProfileReplacementRecovery
{
    private const string JournalName = "replacement.json";
    private const string CommittedName = "replacement.done";
    private const int MaximumEntries = 100_000;
    private const long MaximumJournalBytes = 64 * 1024 * 1024;

    internal sealed record Entry(string Target, bool Existed);

    public static void Begin(string root, string staging, IReadOnlyList<Entry> entries,
        Func<string, bool> isManaged, CancellationToken token)
    {
        if (entries.Count is 0 or > MaximumEntries) throw InvalidJournal();
        var temporary = Path.Combine(staging, JournalName + ".tmp");
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WriteStartArray("Entries");
                foreach (var entry in entries)
                {
                    token.ThrowIfCancellationRequested();
                    RejectLinks(ResolveTarget(root, entry.Target, isManaged));
                    writer.WriteStartObject();
                    writer.WriteString("Target", entry.Target);
                    writer.WriteBoolean("Existed", entry.Existed);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            if (stream.Length > MaximumJournalBytes) throw InvalidJournal();
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, Path.Combine(staging, JournalName));
    }

    public static string BackupPath(string staging, int index) =>
        Path.Combine(staging, "backup", index.ToString(CultureInfo.InvariantCulture));

    public static void Commit(string staging) =>
        File.Move(Path.Combine(staging, JournalName), Path.Combine(staging, CommittedName));

    public static void Recover(string root, Func<string, bool> isManaged)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(isManaged);
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var temporaryRoot = Path.Combine(root, ".tmp");
        if (!Directory.Exists(temporaryRoot) ||
            (File.GetAttributes(temporaryRoot) & FileAttributes.ReparsePoint) != 0) return;

        foreach (var staging in Directory.EnumerateDirectories(temporaryRoot, "import-*"))
        {
            if (!Guid.TryParseExact(Path.GetFileName(staging).AsSpan("import-".Length), "N", out _) ||
                (File.GetAttributes(staging) & FileAttributes.ReparsePoint) != 0) continue;
            if (HasJournal(staging)) Rollback(root, staging, isManaged);
            else if (!File.Exists(Path.Combine(staging, CommittedName))) continue;

            try
            {
                RejectLinks(staging);
                Directory.Delete(staging, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Log.Logger.WriteSafeFailure(error, "OnboardingImportCleanup", stage: "RecoverStaging");
            }
        }
    }

    public static bool HasJournal(string staging)
    {
        try
        {
            var attributes = File.GetAttributes(Path.Combine(staging, JournalName));
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ? throw InvalidJournal() : true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    public static void Rollback(string root, string staging, Func<string, bool> isManaged)
    {
        RejectLinks(root);
        var journal = Path.Combine(staging, JournalName);
        RejectLinks(journal);
        var entries = ReadJournal(journal);
        var paths = new (string Target, string Backup, bool Existed)[entries.Length];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            var target = ResolveTarget(root, entry.Target, isManaged);
            if (!seen.Add(target)) throw InvalidJournal();
            var backup = BackupPath(staging, index);
            RejectLinks(target);
            RejectLinks(backup);
            if (entry.Existed && !File.Exists(backup) && !File.Exists(target))
                throw new IOException("An original profile file is missing from the replacement backup.");
            paths[index] = (target, backup, entry.Existed);
        }

        foreach (var (target, backup, existed) in paths.Reverse())
        {
            if (!existed)
            {
                File.Delete(target);
            }
            else if (File.Exists(backup))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(backup, target, overwrite: true);
            }
        }
        File.Delete(journal);
    }

    private static string ResolveTarget(string root, string relative, Func<string, bool> isManaged)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) ||
            relative.AsSpan().ContainsAny(Path.GetInvalidPathChars()) || relative.Contains(':') ||
            relative.Split('/', '\\').Any(segment => segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ')))
            throw InvalidJournal();
        var target = Path.GetFullPath(Path.Combine(root, relative));
        if (!target.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) ||
            !IsAllowedTarget(Path.GetRelativePath(root, target), isManaged)) throw InvalidJournal();
        return target;
    }

    private static bool IsAllowedTarget(string relative, Func<string, bool> isManaged)
    {
        relative = relative.Replace('\\', '/');
        if (relative.Equals(ProfileTransferFormat.Vault, StringComparison.OrdinalIgnoreCase) ||
            relative.Equals(ProfileTransferFormat.Vault + ".network", StringComparison.OrdinalIgnoreCase) ||
            relative.Equals(PasswordCredentialStore.DeviceUnlockFileName, StringComparison.OrdinalIgnoreCase) ||
            isManaged(relative)) return true;
        const string logsPrefix = "logs/imported-";
        if (!relative.StartsWith(logsPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        var separator = relative.IndexOf('/', logsPrefix.Length);
        return separator > logsPrefix.Length && Guid.TryParseExact(relative.AsSpan(logsPrefix.Length,
            separator - logsPrefix.Length), "N", out _);
    }

    private static void RejectLinks(string path)
    {
        for (var current = path; current is not null; current = Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Profile paths must not contain links.");
    }

    private static Entry[] ReadJournal(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > MaximumJournalBytes) throw InvalidJournal();
            using var document = JsonDocument.Parse(stream);
            var value = document.RootElement;
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("Entries", out var entries) ||
                entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() is 0 or > MaximumEntries)
                throw InvalidJournal();
            var result = new Entry[entries.GetArrayLength()];
            var index = 0;
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object ||
                    !entry.TryGetProperty("Target", out var target) || target.ValueKind != JsonValueKind.String ||
                    !entry.TryGetProperty("Existed", out var existed) ||
                    existed.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw InvalidJournal();
                result[index++] = new Entry(target.GetString()!, existed.GetBoolean());
            }
            return result;
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("The profile replacement recovery journal is invalid.", error);
        }
    }

    private static InvalidDataException InvalidJournal() => new("The profile replacement recovery journal is invalid.");
}
