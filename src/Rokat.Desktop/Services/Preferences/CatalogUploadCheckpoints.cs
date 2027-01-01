using System.Diagnostics;
using System.Text.Json;
using Rokat.Client.Application.Diagnostics;
using Rokat.Client.Core.Connections;
using Rokat.Client.Core.Files;
using Rokat.Desktop.Infrastructure.Storage;
using Serilog;

namespace Rokat.Desktop.Services.Preferences;

/// <summary>Persists bounded catalog upload checkpoints and throttles progress writes between state changes.</summary>
internal sealed class CatalogUploadCheckpoints(string path)
{
    private long _lastSavedAt;
    private readonly Lock _gate = new();
    private readonly Lock _writeGate = new();
    private long _version;
    private (long Version, SavedFileUpload[] Uploads)? _pending;
    private Task? _worker;

    public static string PathFor(ServerContext context) =>
        DesktopProfileFiles.CatalogUploadPath(context.ServerAddress, context.InstanceId, context.UserId);

    public FileUploadCheckpointRead Read(Uri serverAddress)
    {
        var restored = FileUploadCheckpointStore.Read(path, serverAddress, DesktopProfileFiles.Adapter);
        if (restored.HadErrors)
            Log.Warning("Catalog upload checkpoints contained invalid or unreadable entries");
        return restored;
    }

    public bool TrySave(IEnumerable<SavedFileUpload> uploads, bool checkpoint)
    {
        var now = Stopwatch.GetTimestamp();
        if (checkpoint)
        {
            lock (_gate)
            {
                if (_lastSavedAt != 0 &&
                    Stopwatch.GetElapsedTime(_lastSavedAt, now) < TimeSpan.FromMilliseconds(250)) return true;
                _lastSavedAt = now;
                _pending = (++_version, [.. uploads]);
                _worker ??= Task.Run(WriteProgressAsync);
                return true;
            }
        }

        var snapshot = uploads.ToArray();
        lock (_gate)
        {
            ++_version;
            _lastSavedAt = now;
        }
        lock (_writeGate) return Write(snapshot);
    }

    private async Task WriteProgressAsync()
    {
        while (true)
        {
            (long Version, SavedFileUpload[] Uploads) item;
            lock (_gate)
            {
                if (_pending is not { } pending)
                {
                    _worker = null;
                    return;
                }
                item = pending;
                _pending = null;
            }

            lock (_writeGate)
            {
                lock (_gate)
                {
                    if (item.Version != _version) continue;
                }
                Write(item.Uploads);
            }
            await Task.Yield();
        }
    }

    public Task FlushAsync()
    {
        lock (_gate) return _worker ?? Task.CompletedTask;
    }

    private bool Write(SavedFileUpload[] uploads)
    {
        try
        {
            DesktopProfileFiles.Adapter.Write(path,
                JsonSerializer.SerializeToUtf8Bytes(uploads,
                    RokatDesktopJsonContext.Default.SavedFileUploadArray));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Logger.WriteSafeFailure(exception, "SaveCatalogUploadCheckpoints");
            return false;
        }
    }
}
