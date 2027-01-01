using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Core.Text;

/// <summary>Spills cold messages and personalized reactions into a leased process-local session archive.</summary>
internal sealed class TextSessionHistoryStore(string? directory) : IDisposable
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task>> CleanupTasks = new();
    private const int MaximumRecordBytes = 16 * 1024 * 1024;
    private const int MinimumDiscardedBytes = 8 * 1024 * 1024;
    private readonly string _root = directory ?? Path.Combine(Path.GetTempPath(), "Rokat", "text-history");
    private readonly Dictionary<Guid, ChannelArchive> _channels = [];
    private string? _session;
    private FileStream? _lease;
    private bool _disposed;
    private Task? _cleanup;
    private int _compactionFailureLogged;
    // Writers append at explicit offsets. Readers can use published offsets while a spill or
    // compaction is in progress. Only publishing an index entry or swapping handles needs both locks.
    private readonly Lock _writer = new();
    private readonly Lock _indexGate = new();
    private long _version;
    private int _foregroundWriters;

    public long Version => Volatile.Read(ref _version);

    /// <summary>Writes a spill batch independently of the live message lock if the archive is unchanged.</summary>
    public long? TryWriteBatch(Guid scope, IReadOnlyList<SpillEntry> entries, long expectedVersion)
    {
        foreach (var entry in entries)
        {
            lock (_writer)
            {
                if (_version != expectedVersion || _disposed || Volatile.Read(ref _foregroundWriters) != 0)
                    return null;
                var reactions = entry.Reactions ?? ReadCore(scope, entry.Message.MessageId)?.Reactions;
                WriteCore(scope, entry.Message.MessageId, entry.Message, reactions);
                expectedVersion = ++_version;
            }
        }
        return expectedVersion;
    }

    public Task InitializeAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _cleanup ??= CleanupTasks.GetOrAdd(Path.GetFullPath(_root), static root =>
            new Lazy<Task>(() => Task.Run(() => CleanupRoot(root)))).Value;
    }

    private static void CleanupRoot(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            foreach (var previous in Directory.EnumerateDirectories(root, "session-*"))
                try
                {
                    var previousLease = Path.Combine(previous, "lease");
                    if (!File.Exists(previousLease) && Directory.GetLastWriteTimeUtc(previous) <
                        DateTime.UtcNow.AddHours(-1))
                    {
                        Directory.Delete(previous, true);
                        continue;
                    }

                    using (new FileStream(previousLease, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                    }

                    Directory.Delete(previous, true);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private Lock.Scope EnterForegroundWrite()
    {
        Interlocked.Increment(ref _foregroundWriters);
        try { return _writer.EnterScope(); }
        finally { Interlocked.Decrement(ref _foregroundWriters); }
    }

    public void Write(Guid scope, Guid messageId, MessageDto? message, ReactionStateSnapshot? reactions)
    {
        using var writer = EnterForegroundWrite();
        ++_version;
        WriteCore(scope, messageId, message, reactions);
    }

    private void WriteCore(Guid scope, Guid messageId, MessageDto? message, ReactionStateSnapshot? reactions)
    {
        var channel = GetChannel(scope);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new ArchiveEntry(message, reactions),
            ClientCoreJsonContext.Default.ArchiveEntry);
        if (bytes.Length > MaximumRecordBytes)
            throw new InvalidDataException("The session history record is too large.");
        var recordLength = sizeof(int) + bytes.Length;
        var replacing = channel.Entries.TryGetValue(messageId, out var previous);
        if (replacing && previous.Length == recordLength && Matches(channel.Handle, previous, bytes)) return;

        var offset = RandomAccess.GetLength(channel.Handle);
        Span<byte> length = stackalloc byte[sizeof(int)];
        BitConverter.TryWriteBytes(length, bytes.Length);
        RandomAccess.Write(channel.Handle, length, offset);
        RandomAccess.Write(channel.Handle, bytes, offset + length.Length);
        lock (_indexGate)
        {
            channel.Entries[messageId] = new ArchiveRecord(offset, recordLength, message?.Version ?? 0);
            channel.LiveBytes += recordLength - previous.Length;
            if (message is not null)
            {
                var entry = new SequenceEntry(message.Sequence, messageId);
                channel.Sequences.Remove(entry);
                channel.Sequences.Add(entry);
            }
        }
        var total = offset + recordLength;
        if (!channel.CompactionPending && total >= channel.CompactAfterLength &&
            total - channel.LiveBytes >= Math.Max(MinimumDiscardedBytes, channel.LiveBytes))
        {
            // Live edits may hold the caller's history lock. Never rewrite the archive on that path.
            channel.CompactionPending = true;
            _ = Task.Run(() =>
            {
                lock (_writer)
                {
                    channel.CompactionPending = false;
                    if (!channel.Handle.IsClosed) Compact(channel);
                }
            });
        }
    }

    private static void ReadExactly(SafeFileHandle file, Span<byte> buffer, long offset)
    {
        while (!buffer.IsEmpty)
        {
            var count = RandomAccess.Read(file, buffer, offset);
            if (count == 0) throw new EndOfStreamException();
            buffer = buffer[count..];
            offset += count;
        }
    }

    private static bool Matches(SafeFileHandle file, ArchiveRecord record, ReadOnlySpan<byte> bytes)
    {
        if (record.Offset > RandomAccess.GetLength(file) - record.Length) return false;
        Span<byte> buffer = stackalloc byte[4096];
        ReadExactly(file, buffer[..sizeof(int)], record.Offset);
        if (BitConverter.ToInt32(buffer) != bytes.Length) return false;
        var offset = record.Offset + sizeof(int);
        while (!bytes.IsEmpty)
        {
            var chunk = buffer[..Math.Min(bytes.Length, buffer.Length)];
            ReadExactly(file, chunk, offset);
            if (!bytes[..chunk.Length].SequenceEqual(chunk)) return false;
            bytes = bytes[chunk.Length..];
            offset += chunk.Length;
        }
        return true;
    }

    private void Compact(ChannelArchive channel)
    {
        var path = Path.Combine(_session!, $"{Guid.NewGuid():N}.history");
        SafeFileHandle? replacement = null;
        try
        {
            replacement = OpenArchive(path);
            var entries = new Dictionary<Guid, ArchiveRecord>(channel.Entries.Count);
            Span<byte> buffer = stackalloc byte[4096];
            long position = 0;
            foreach (var (messageId, record) in channel.Entries)
            {
                entries.Add(messageId, record with { Offset = position });
                var remaining = record.Length;
                while (remaining > 0)
                {
                    // Keep the current file intact and yield to live edits instead of blocking a UI reader.
                    if (Volatile.Read(ref _foregroundWriters) != 0) return;
                    var chunk = buffer[..Math.Min(remaining, buffer.Length)];
                    ReadExactly(channel.Handle, chunk, record.Offset + record.Length - remaining);
                    RandomAccess.Write(replacement, chunk, position);
                    position += chunk.Length;
                    remaining -= chunk.Length;
                }
            }

            // All writes above are unbuffered at the managed layer. Publish the new index in one step.
            lock (_indexGate)
            {
                (channel.Handle, replacement) = (replacement, channel.Handle);
                channel.Entries = entries;
                channel.CompactAfterLength = 0;
            }
            Interlocked.Exchange(ref _compactionFailureLogged, 0);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The archive is still readable. Wait for more obsolete data before retrying the rewrite.
            channel.CompactAfterLength = RandomAccess.GetLength(channel.Handle) + MinimumDiscardedBytes;
            if (Interlocked.Exchange(ref _compactionFailureLogged, 1) == 0)
                ClientFailureDiagnostics.Record(exception, "Text.LocalHistoryArchive", stage: "Compact",
                    failureCode: "ArchiveCompactionFailed");
        }
        finally
        {
            try
            {
                replacement?.Dispose();
            }
            catch (IOException)
            {
                // The discarded stream is never needed by the live index.
            }
        }
    }

    /// <summary>Checks a sequence against the compact archive index without reading message bodies.</summary>
    public bool HasSequenceConflict(MessageDto message)
    {
        lock (_indexGate)
            return _channels.TryGetValue(message.ChannelId, out var channel) &&
                   channel.Sequences.TryGetValue(new SequenceEntry(message.Sequence, Guid.Empty), out var known) &&
                   known.MessageId != message.MessageId;
    }

    public ArchiveEntry? Read(Guid scope, Guid messageId, long? newerThanVersion = null)
    {
        lock (_indexGate) return ReadCore(scope, messageId, newerThanVersion);
    }

    private ArchiveEntry? ReadCore(Guid scope, Guid messageId, long? newerThanVersion = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_channels.TryGetValue(scope, out var channel) ||
            !channel.Entries.TryGetValue(messageId, out var record) ||
            record.MessageVersion <= newerThanVersion) return null;
        try
        {
            Span<byte> length = stackalloc byte[sizeof(int)];
            ReadExactly(channel.Handle, length, record.Offset);
            var count = BitConverter.ToInt32(length);
            if (count <= 0 || count != record.Length - sizeof(int) ||
                count > MaximumRecordBytes)
                throw new InvalidDataException("The session history record is incomplete or invalid.");
            var bytes = new byte[count];
            ReadExactly(channel.Handle, bytes, record.Offset + sizeof(int));
            return JsonSerializer.Deserialize(bytes, ClientCoreJsonContext.Default.ArchiveEntry)
                   ?? throw new InvalidDataException("The session history record is empty.");
        }
        catch (Exception exception) when (exception is EndOfStreamException or JsonException)
        {
            throw new InvalidDataException("The session history record is incomplete or invalid.", exception);
        }
    }

    public IReadOnlyList<MessageDto> ReadPage(Guid scope, long? before, long? after, int limit, bool newestFirst)
    {
        lock (_indexGate) return ReadPageCore(scope, before, after, limit, newestFirst);
    }

    private IReadOnlyList<MessageDto> ReadPageCore(Guid scope, long? before, long? after, int limit, bool newestFirst)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (limit <= 0 || before is <= 1 || after == long.MaxValue ||
            !_channels.TryGetValue(scope, out var channel))
            return [];
        var minimum = after.HasValue ? Math.Max(1, after.Value + 1) : 1;
        var maximum = before.HasValue ? before.Value - 1 : long.MaxValue;
        if (minimum > maximum) return [];
        var range = channel.Sequences.GetViewBetween(new SequenceEntry(minimum, Guid.Empty),
            new SequenceEntry(maximum, Guid.Empty));
        var entries = newestFirst ? range.Reverse() : range;
        return (MessageDto[])[.. entries.Take(limit).Select(entry => Read(scope, entry.MessageId)?.Message)
            .OfType<MessageDto>().OrderBy(item => item.Sequence)];
    }

    public void Clear(Guid scope)
    {
        using var writer = EnterForegroundWrite();
        lock (_indexGate)
        {
            ++_version;
            ClearCore(scope);
        }
    }

    private void ClearCore(Guid scope)
    {
        if (!_channels.Remove(scope, out var channel)) return;
        channel.Handle.Dispose();
    }

    public void Clear()
    {
        using var writer = EnterForegroundWrite();
        lock (_indexGate)
        {
            ++_version;
            ClearAllCore();
        }
    }

    private void ClearAllCore()
    {
        foreach (var scope in _channels.Keys.ToArray())
            try
            {
                ClearCore(scope);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
    }

    private ChannelArchive GetChannel(Guid scope)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_channels.TryGetValue(scope, out var channel)) return channel;
        if (_session is null)
        {
            InitializeAsync().GetAwaiter().GetResult();
            Directory.CreateDirectory(_root);
            var session = Path.Combine(_root, $"session-{Guid.NewGuid():N}");
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(session);
            else
                Directory.CreateDirectory(session,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _lease = new FileStream(Path.Combine(session, "lease"), FileMode.CreateNew, FileAccess.ReadWrite,
                FileShare.None);
            _session = session;
        }

        var path = Path.Combine(_session, $"{scope:N}.history");
        channel = new ChannelArchive(OpenArchive(path));
        lock (_indexGate) _channels[scope] = channel;
        return channel;
    }

    private static SafeFileHandle OpenArchive(string path) =>
        File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            FileOptions.DeleteOnClose | FileOptions.Asynchronous);

    public void Dispose()
    {
        using var writer = EnterForegroundWrite();
        lock (_indexGate) DisposeCore();
    }

    private void DisposeCore()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            ClearAllCore();
        }
        finally
        {
            try
            {
                _lease?.Dispose();
            }
            finally
            {
                _lease = null;
                if (_session is not null)
                {
                    try
                    {
                        Directory.Delete(_session, true);
                    }
                    catch (IOException)
                    {
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }

                    _session = null;
                }
            }
        }
    }

    internal sealed record ArchiveEntry(MessageDto? Message, ReactionStateSnapshot? Reactions);
    internal sealed record SpillEntry(MessageDto Message, ReactionStateSnapshot? Reactions);

    private readonly record struct ArchiveRecord(long Offset, int Length, long MessageVersion);

    private readonly record struct SequenceEntry(long Sequence, Guid MessageId);

    /// <summary>Keeps only compact identifiers and offsets for one channel's cold records.</summary>
    private sealed class ChannelArchive(SafeFileHandle handle)
    {
        public SafeFileHandle Handle { get; set; } = handle;
        public Dictionary<Guid, ArchiveRecord> Entries { get; set; } = [];
        public long LiveBytes { get; set; }
        public long CompactAfterLength { get; set; }
        public bool CompactionPending { get; set; }

        public SortedSet<SequenceEntry> Sequences { get; } = new(
            Comparer<SequenceEntry>.Create(static (left, right) => left.Sequence.CompareTo(right.Sequence)));
    }
}
