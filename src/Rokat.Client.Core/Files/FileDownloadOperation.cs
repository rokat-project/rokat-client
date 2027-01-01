using System.Diagnostics;
using Rokat.Client.Core.Transport;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Core.Files;

/// <summary>Tracks a streamed atomic save with byte progress, cancellation and retry after failure.</summary>
public sealed class FileDownloadOperation
{
    private readonly Func<IProgress<long>, CancellationToken, Task<string>> _save;
    private readonly Lock _gate = new();
    private CancellationTokenSource? _cancellation;
    private Task _work = Task.CompletedTask;
    private bool _running;
    private bool _cancelRequested;
    private long _receivedBytes;
    private long _lastProgressAt;
    private FileDownloadState _state;
    private Exception? _failure;
    private string? _savedPath;

    public FileDownloadOperation(string fileName, long size,
        Func<IProgress<long>, CancellationToken, Task<string>> save)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        FileName = fileName;
        Size = size;
        _save = save;
    }

    public string FileName { get; }
    public long Size { get; }
    public long ReceivedBytes => Interlocked.Read(ref _receivedBytes);
    public double Progress => 100d * ReceivedBytes / Size;

    public FileDownloadState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    public Exception? Failure
    {
        get
        {
            lock (_gate)
            {
                return _failure;
            }
        }
    }

    public string? SavedPath
    {
        get
        {
            lock (_gate)
            {
                return _savedPath;
            }
        }
    }

    public event Action? Changed;

    public Task WaitAsync()
    {
        lock (_gate)
        {
            return _work;
        }
    }

    public Task StartAsync(CancellationToken lifetime = default, CancellationToken request = default)
    {
        Task attempt;
        lock (_gate)
        {
            if (_running || _state is FileDownloadState.Completed or FileDownloadState.Cancelled) return _work;
            _running = true;
            _cancelRequested = false;
            _failure = null;
            Interlocked.Exchange(ref _receivedBytes, 0);
            _lastProgressAt = 0;
            _state = FileDownloadState.Downloading;
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime, request);
            var token = _cancellation.Token;
            attempt = _work = Task.Run(() => RunAsync(token), CancellationToken.None);
        }

        Changed?.Invoke();
        return attempt;
    }

    public async Task CancelAsync()
    {
        Task work;
        lock (_gate)
        {
            if (_state is FileDownloadState.Completed or FileDownloadState.Cancelled) return;
            _cancelRequested = true;
            _cancellation?.Cancel();
            if (!_running) _state = FileDownloadState.Cancelled;
            work = _work;
        }

        await work.ConfigureAwait(false);
        Changed?.Invoke();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = await _save(new DownloadProgress(ReportProgress), cancellationToken).ConfigureAwait(false);
            // A successful atomic save wins a cancellation that arrived after the file was published.
            lock (_gate)
            {
                _savedPath = path;
                _state = FileDownloadState.Completed;
            }

            Interlocked.Exchange(ref _receivedBytes, Size);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_gate)
            {
                _state = FileDownloadState.Cancelled;
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            bool failed;
            lock (_gate)
            {
                _failure = exception;
                _state = _cancelRequested || cancellationToken.IsCancellationRequested
                    ? FileDownloadState.Cancelled
                    : FileDownloadState.Failed;
                failed = _state == FileDownloadState.Failed;
            }

            var expectedApiRejection = exception is AppApiException { StatusCode: >= 400 and < 500 and not (408 or 429) };
            if (failed && !expectedApiRejection)
                ClientFailureDiagnostics.Record(exception, "FileTransfer.Download",
                    stage: "SaveFailed", durationMilliseconds: Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        finally
        {
            lock (_gate)
            {
                // Access can be withdrawn while failure diagnostics are being delivered.
                // A published file still wins cancellation, a failed one must not offer retry.
                if (_state == FileDownloadState.Failed && cancellationToken.IsCancellationRequested)
                    _state = FileDownloadState.Cancelled;
                _running = false;
                _cancellation?.Dispose();
                _cancellation = null;
            }

            Changed?.Invoke();
        }
    }

    private void ReportProgress(long received)
    {
        Interlocked.Exchange(ref _receivedBytes, Math.Clamp(received, 0, Size));
        var now = Stopwatch.GetTimestamp();
        if (_lastProgressAt != 0 && Stopwatch.GetElapsedTime(_lastProgressAt, now) <
            TimeSpan.FromMilliseconds(100)) return;
        _lastProgressAt = now;
        Changed?.Invoke();
    }

    /// <summary>Reports received bytes synchronously without retaining a UI synchronization context.</summary>
    private sealed class DownloadProgress(Action<long> update) : IProgress<long>
    {
        public void Report(long value)
        {
            update(value);
        }
    }
}

public enum FileDownloadState
{
    Queued,
    Downloading,
    Completed,
    Failed,
    Cancelled
}
