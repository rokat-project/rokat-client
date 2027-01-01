using System.Text;

namespace Rokat.Desktop.Models.Files;

/// <summary>Indexes a private UTF-8 preview on disk so the full viewer only decodes its realized text pages.</summary>
public sealed class FileContentDocument : IDisposable
{
    private readonly string _path;
    private readonly FileStream _store;
    private readonly List<FileContentPage> _pages = [];
    public IReadOnlyList<FileContentPage> Pages => _pages;

    private FileContentDocument()
    {
        var directory = Path.Combine(Path.GetTempPath(), "Rokat", "previews");
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, Guid.NewGuid().ToString("N"));
        _store = new FileStream(_path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete,
            16 * 1024, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
    }

    public static Task<FileContentDocument> LoadAsync(Func<Stream, CancellationToken, Task> read,
        CancellationToken token)
    {
        return Task.Run(() => LoadCoreAsync(read, token), token);
    }

    private static async Task<FileContentDocument> LoadCoreAsync(Func<Stream, CancellationToken, Task> read,
        CancellationToken token)
    {
        var document = new FileContentDocument();
        try
        {
            await read(document._store, token).ConfigureAwait(false);
            await document._store.FlushAsync(token).ConfigureAwait(false);
            await document.IndexAsync(token).ConfigureAwait(false);
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    private async Task IndexAsync(CancellationToken token)
    {
        const int chunkSize = 32 * 1024;
        var buffer = new byte[chunkSize + 4];
        long position = 0, start = 0;
        var lineBreaks = 0;
        var hasTextAfterLastLineBreak = false;
        while (true)
        {
            var requested = (int)Math.Min(buffer.Length, _store.Length - position);
            var count = 0;
            while (count < requested)
            {
                var read = await RandomAccess.ReadAsync(_store.SafeFileHandle,
                    buffer.AsMemory(count, requested - count), position + count, token).ConfigureAwait(false);
                if (read == 0) break;
                count += read;
            }

            if (count == 0) break;
            var chunkEnd = Math.Min(count, chunkSize);
            var processed = 0;
            for (var i = 0; i < chunkEnd;)
            {
                var offset = position + i;
                var tokenLength = GetLineBreakLength(buffer, i, count);
                // Break long physical lines only at UTF-8 character boundaries; no content is removed.
                if (offset - start >= 16 * 1024 && (buffer[i] & 0xc0) != 0x80)
                {
                    AddPage(start, offset, lineBreaks, hasTextAfterLastLineBreak);
                    start = offset;
                    lineBreaks = 0;
                }

                if (tokenLength > 0)
                {
                    lineBreaks++;
                    hasTextAfterLastLineBreak = false;
                    i += tokenLength;
                    var end = position + i;
                    if (end - start >= 4096)
                    {
                        AddPage(start, end, lineBreaks, hasTextAfterLastLineBreak);
                        start = end;
                        lineBreaks = 0;
                    }
                }
                else
                {
                    hasTextAfterLastLineBreak = true;
                    i += GetUtf8CharacterLength(buffer[i], count - i);
                }

                processed = i;
            }

            position += processed;
        }

        if (position > start) AddPage(start, position, lineBreaks, hasTextAfterLastLineBreak);
    }

    private void AddPage(long start, long end, int lineBreaks, bool hasTextAfterLastLineBreak)
    {
        var lines = lineBreaks + (hasTextAfterLastLineBreak ? 1 : 0);
        _pages.Add(new FileContentPage(this, start, checked((int)(end - start)), Math.Max(1, lines)));
    }

    private static int GetLineBreakLength(byte[] buffer, int index, int count)
    {
        return buffer[index] switch
        {
            0x0A or 0x0B or 0x0C => 1,
            0x0D => index + 1 < count && buffer[index + 1] == 0x0A ? 2 : 1,
            0xC2 when index + 1 < count && buffer[index + 1] == 0x85 => 2,
            0xE2 when index + 2 < count && buffer[index + 1] == 0x80 &&
                      buffer[index + 2] is 0xA8 or 0xA9 => 3,
            _ => 0
        };
    }

    private static int GetUtf8CharacterLength(byte firstByte, int remainingBytes)
    {
        return firstByte switch
        {
            >= 0xC2 and <= 0xDF when remainingBytes >= 2 => 2,
            >= 0xE0 and <= 0xEF when remainingBytes >= 3 => 3,
            >= 0xF0 and <= 0xF4 when remainingBytes >= 4 => 4,
            _ => 1
        };
    }

    internal async Task<string> ReadPageAsync(long offset, int length, CancellationToken token)
    {
        var bytes = new byte[length];
        var read = 0;
        while (read < length)
        {
            var count = await RandomAccess.ReadAsync(_store.SafeFileHandle, bytes.AsMemory(read), offset + read, token)
                .ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException();
            read += count;
        }

        return Encoding.UTF8.GetString(bytes);
    }

    public async Task<string> ReadAllAsync(CancellationToken token)
    {
        await using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            16 * 1024, FileOptions.Asynchronous);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _store.Dispose();
    }
}

/// <summary>Describes one lazily decoded part of a complete text file or archive listing.</summary>
public sealed record FileContentPage(FileContentDocument Document, long Offset, int Length, int Lines)
{
    public Task<string> ReadAsync(CancellationToken token)
    {
        return Document.ReadPageAsync(Offset, Length, token);
    }
}
