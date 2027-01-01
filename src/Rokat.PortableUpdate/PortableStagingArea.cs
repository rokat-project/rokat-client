namespace Rokat.PortableUpdate;

/// <summary>Reserves one private extraction directory per installation and retires it after an interrupted copy.</summary>
internal sealed class PortableStagingArea : IDisposable
{
    private readonly FileStream _journal;
    private readonly PortableUpdateStore _store;

    private PortableStagingArea(PortableUpdateStore store, FileStream journal, string path)
    {
        _store = store;
        _journal = journal;
        DirectoryPath = path;
    }

    public string DirectoryPath { get; }

    /// <summary>The OS releases the exclusive journal on process termination. No active copy may be cleaned.</summary>
    public static PortableStagingArea Begin(PortableUpdateStore store)
    {
        var journal = Open(store, FileMode.OpenOrCreate);
        try
        {
            Recover(store, journal);
            var id = Guid.NewGuid();
            var directory = Incoming(store, id);
            PortableUpdateStore.RejectLinks(directory);
            if (Directory.Exists(directory)) throw new IOException("Temporary update directory already exists.");
            journal.Write(id.ToByteArray());
            journal.Flush(flushToDisk: true);
            Directory.CreateDirectory(directory);
            return new PortableStagingArea(store, journal, directory);
        }
        catch
        {
            journal.Dispose();
            throw;
        }
    }

    public static void Resume(PortableUpdateStore store)
    {
        if (!File.Exists(JournalPath(store))) return;
        try
        {
            using var journal = Open(store, FileMode.Open);
            Recover(store, journal);
        }
        catch (PortableUpdateBusyException) { } // The live staging process owns the journal.
    }

    private static FileStream Open(PortableUpdateStore store, FileMode mode)
    {
        var path = JournalPath(store);
        PortableUpdateStore.RejectLinks(path);
        try { return new FileStream(path, mode, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException error) when (PortableUpdateStore.IsSharingViolation(error))
        { throw new PortableUpdateBusyException(); }
    }

    private static string JournalPath(PortableUpdateStore store) => Path.Combine(store.Metadata, "staging.lock");
    private static string Incoming(PortableUpdateStore store, Guid id) =>
        Path.Combine(store.Metadata, "incoming-" + id.ToString("N"));

    private static void Recover(PortableUpdateStore store, FileStream journal)
    {
        switch (journal.Length)
        {
            case 0:
                return;
            case 16:
                {
                    Span<byte> bytes = stackalloc byte[16];
                    journal.Position = 0;
                    journal.ReadExactly(bytes);
                    var directory = Incoming(store, new Guid(bytes));
                    PortableUpdateStore.RejectLinks(directory);
                    if (Directory.Exists(directory))
                    {
                        var payload = Path.Combine(directory, "payload");
                        if (Directory.Exists(payload)) RemovePayload(payload);
                        foreach (var name in new[] { "package.zip", "manifest.json" })
                        {
                            var path = Path.Combine(directory, name);
                            PortableUpdateStore.RejectLinks(path);
                            File.Delete(path);
                        }
                        Directory.Delete(directory, recursive: false);
                    }
                    break;
                }
        }
        // A torn reservation precedes creation of any payload. A failed cleanup above retains the journal.
        journal.SetLength(0);
        journal.Position = 0;
        journal.Flush(flushToDisk: true);
    }

    // Only the freshly reserved, unpublished payload tree is expendable. Never follow links.
    public static void RemovePayload(string directory)
    {
        PortableUpdateStore.RejectLinks(directory);
        var directories = new List<string> { directory };
        var files = new List<string>();
        for (var index = 0; index < directories.Count; index++)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directories[index]))
            {
                PortableUpdateStore.RejectLinks(path);
                if (Directory.Exists(path)) directories.Add(path);
                else files.Add(path);
            }
        }
        foreach (var file in files) File.Delete(file);
        foreach (var child in directories.OrderByDescending(path => path.Length)) Directory.Delete(child, recursive: false);
    }

    public void Dispose()
    {
        try { Recover(_store, _journal); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        { _store.Log("Extraction cleanup deferred: " + error.GetType().Name); }
        finally { _journal.Dispose(); }
    }
}
