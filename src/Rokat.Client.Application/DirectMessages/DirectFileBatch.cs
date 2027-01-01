using Rokat.Client.Core.DirectMessages;
using Rokat.Client.Core.Files;

namespace Rokat.Client.Application.DirectMessages;

/// <summary>Owns the ordered offer, pinned sources, recipient consent and independent outcomes of one invitation.</summary>
internal sealed class DirectFileBatch : IDisposable
{
    // Bound simultaneously pinned handles as well as the size of the encrypted signaling envelope.
    internal const int MaximumCount = 128;
    private readonly Lock _gate = new();
    private readonly Item[] _items;
    private int[]? _accepted;
    private long _startedAt;

    private DirectFileBatch(DirectFileDescriptor[] files, IReadOnlyList<FileStream>? sources)
    {
        _items = files.Select((file, index) => new Item(file, sources?[index])).ToArray();
    }

    public Guid Id => _items[0].File.Id;
    public bool IsGroup => _items.Length > 1;

    public static DirectFileBatch? Create(DirectFileDescriptor[] files,
        IReadOnlyList<FileStream>? sources = null)
    {
        if (files.Length is 0 or > MaximumCount ||
            sources is not null && sources.Count != files.Length) return null;
        var ids = new HashSet<Guid>();
        long total = 0;
        foreach (var file in files)
        {
            if (file is null || file.Id == Guid.Empty || !ids.Add(file.Id) || file.Size < 0 ||
                file.Size > long.MaxValue - total || !IsSafeName(file.Name)) return null;
            total += file.Size;
        }
        return new DirectFileBatch(files, sources);
    }

    private static bool IsSafeName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 255 && name.TrimEnd() == name &&
        !name.EndsWith('.') && !WindowsFileName.IsReserved(name) &&
        !name.Any(c => char.IsControl(c) || "<>:\"/\\|?*".Contains(c));

    public bool CanAccept(int[] indices) =>
        indices.Length > 0 && indices.Length <= _items.Length &&
        indices.All(index => (uint)index < (uint)_items.Length) && indices.Distinct().Count() == indices.Length;

    public bool AllSelectedFilesResolved
    {
        get
        {
            lock (_gate)
                return _accepted is not null && _accepted.All(index =>
                    _items[index].State is DirectFileState.Completed or DirectFileState.Cancelled);
        }
    }

    public void Accept(int[]? indices)
    {
        lock (_gate)
        {
            if (_accepted is not null || indices is null || !CanAccept(indices))
                throw new InvalidDataException("Invalid file selection.");
            _accepted = indices.Order().ToArray();
            for (var index = 0; index < _items.Length; index++)
            {
                if (_accepted.Contains(index)) continue;
                _items[index].State = DirectFileState.Declined;
                _items[index].Source?.Dispose();
            }
        }
    }

    public bool RequestSkip(int index)
    {
        lock (_gate)
        {
            if (!IsGroup || _accepted is null || (uint)index >= (uint)_items.Length) return false;
            var item = _items[index];
            if (item.SkipRequested || item.State is not (DirectFileState.Waiting or DirectFileState.Transferring) ||
                item.State == DirectFileState.Transferring && item.Bytes == item.File.Size) return false;
            item.SkipRequested = true;
            return true;
        }
    }

    public async Task TransferAsync(IDirectFileChannel channel, string? directory, ReadOnlyMemory<byte> key,
        Action<bool> publish, CancellationToken token)
    {
        var accepted = _accepted ?? throw new InvalidOperationException("A file group requires consent.");
        lock (_gate) _startedAt = Environment.TickCount64;
        foreach (var index in accepted)
        {
            token.ThrowIfCancellationRequested();
            var item = _items[index];
            var file = item.File;
            lock (_gate) item.State = DirectFileState.Transferring;
            publish(false);
            var progress = new DirectFileTransfer.TransferProgress(file.Size, bytes =>
            {
                lock (_gate) item.Bytes = bytes;
                publish(bytes == file.Size);
            });
            Func<bool>? skip = IsGroup ? () => item.SkipRequested : null;
            if (item.Source is { } source)
            {
                var completed = await DirectMessageFileTransferCoordinator.SendItemAsync(channel, file.Id, source,
                    file.Size, key, true, progress, skip, token).ConfigureAwait(false);
                lock (_gate)
                {
                    item.State = completed ? DirectFileState.Completed : DirectFileState.Cancelled;
                    item.SkipRequested = !completed;
                }
                source.Dispose();
            }
            else
            {
                await DirectMessageFileTransferCoordinator.ReceiveItemAsync(channel, file.Id, file.Name,
                    file.Size, directory ?? throw new InvalidOperationException("No download directory selected."),
                    key, true, progress, path =>
                    {
                        lock (_gate)
                        {
                            item.SavedPath = path;
                            item.State = path is null ? DirectFileState.Cancelled : DirectFileState.Completed;
                            item.SkipRequested = path is null;
                        }
                    }, skip, index == accepted[^1], token).ConfigureAwait(false);
            }
            publish(false);
        }
    }

    public DirectFileOverview Snapshot(DirectConversationKey key, bool incoming, DirectFileState state)
    {
        lock (_gate)
        {
            if (!IsGroup)
            {
                var item = _items[0];
                return new DirectFileOverview(key, Id, item.File.Name, item.File.Size,
                    state == DirectFileState.Completed ? item.File.Size : item.Bytes, incoming, state)
                { SourcePath = state == DirectFileState.Completed ? null : item.SourcePath };
            }
            var files = _items.Select(item => new DirectFileItemOverview(item.File.Id, item.File.Name,
                item.File.Size, item.Bytes, item.Result(state), item.SkipRequested)
            {
                SourcePath = item.State == DirectFileState.Completed ? null : item.SourcePath
            }).ToArray();
            var included = files.Where(file => file.State is not (DirectFileState.Declined or DirectFileState.Cancelled)).ToArray();
            var elapsed = Environment.TickCount64 - _startedAt;
            var speed = _startedAt == 0 || elapsed < 1000 || state != DirectFileState.Transferring ? 0 :
                (long)(files.Sum(file => file.Bytes) * 1000d / elapsed);
            return new DirectFileOverview(key, Id, files[0].Name, included.Sum(file => file.Size),
                included.Sum(file => file.Bytes), incoming, state)
            { Files = files, BytesPerSecond = speed };
        }
    }

    public DirectMessageSavedFile[] Results(bool incoming, DirectFileState state, string? deviceName)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            return _items.Select(item =>
                new DirectMessageSavedFile(item.File.Id, item.File.Name, item.File.Size, incoming, now,
                    item.SavedPath, deviceName, item.Result(state))).ToArray();
        }
    }

    public void Dispose()
    {
        foreach (var item in _items) item.Source?.Dispose();
    }

    /// <summary>Tracks a single pinned or received file, including the commit made before its receipt.</summary>
    private sealed class Item(DirectFileDescriptor file, FileStream? source)
    {
        public DirectFileDescriptor File { get; } = file;
        public FileStream? Source { get; } = source;
        public string? SourcePath { get; } = source?.Name;
        public string? SavedPath { get; set; }
        public long Bytes { get; set; }
        public volatile bool SkipRequested;
        public DirectFileState State { get; set; } = DirectFileState.Waiting;

        public DirectFileState Result(DirectFileState overall) =>
            State is DirectFileState.Completed or DirectFileState.Declined or DirectFileState.Cancelled ? State :
            SkipRequested && overall >= DirectFileState.Completed ? DirectFileState.Cancelled :
            overall is DirectFileState.Transferring ? State : overall;
    }
}
