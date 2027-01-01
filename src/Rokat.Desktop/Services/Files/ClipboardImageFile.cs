using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Avalonia.Media.Imaging;
using Rokat.Client.Core.Files;
using Rokat.Desktop.Infrastructure.Storage;

namespace Rokat.Desktop.Services.Files;

/// <summary>Keeps a clipboard PNG available for its draft and upload retries, then removes the temporary source.</summary>
internal sealed class ClipboardImageFile : IDisposable
{
    private static readonly ConditionalWeakTable<FileAttachmentDraft, ClipboardImageFile> Sources = new();
    private static readonly ConcurrentDictionary<string, byte> Paths = new();
    private int _disposed;

    static ClipboardImageFile()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            foreach (var path in Paths.Keys) TryDelete(path);
        };
    }

    private ClipboardImageFile(string path)
    {
        SourcePath = path;
        Paths.TryAdd(path, 0);
    }

    public string SourcePath { get; }

    public static Task<ClipboardImageFile> CreateAsync(Bitmap bitmap)
    {
        return Task.Run(() =>
        {
            var directory = DesktopDataDirectory.File(Path.Combine(".tmp", "clipboard"));
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"screenshot-{Guid.NewGuid():N}.png");
            ClipboardImageFile? source = null;
            try
            {
                // Register ownership only after CreateNew succeeds. A collision must never delete another file.
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                source = new ClipboardImageFile(path);
                bitmap.Save(output, PngBitmapEncoderOptions.Default);
                return source;
            }
            catch
            {
                source?.Dispose();
                throw;
            }
        });
    }

    public void RetainFor(FileAttachmentDraft draft)
    {
        Sources.Add(draft, this);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (TryDelete(SourcePath)) Paths.TryRemove(SourcePath, out _);
        else _ = RetryDeleteAsync(SourcePath);
        GC.SuppressFinalize(this);
    }

    ~ClipboardImageFile()
    {
        Dispose();
    }

    private static async Task RetryDeleteAsync(string path)
    {
        // A direct transfer can still hold the source open when its owner releases the image.
        foreach (var delay in new[] { 100, 300, 800, 1500, 3000, 5000 })
        {
            await Task.Delay(delay).ConfigureAwait(false);
            if (!TryDelete(path)) continue;
            Paths.TryRemove(path, out _);
            return;
        }
        // Keep ownership registered for the process-exit cleanup.
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        return false;
    }
}
