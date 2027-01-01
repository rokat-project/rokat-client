using Rokat.Media.Capture;
using Rokat.Media.Diagnostics;

namespace Rokat.Media.Video;

public sealed record LocalCapturePreviewSource(string Id, MediaTrackSource Source, bool IsSelected = false);

public sealed record LocalCapturePreviewState(string Id, bool Unavailable);

/// <summary>Samples independent local sources with bounded ownership, fair rotation and a deadline for unavailable native frames.</summary>
public sealed class LocalCapturePreviewCoordinator(
    Func<MediaTrackSource, IVideoCapture> captureFactory,
    Func<string, IVideoFramePresenter> presenterFactory,
    Action<LocalCapturePreviewState> stateChanged,
    int maximumConcurrentCaptures = 4) : IAsyncDisposable
{
    private readonly Lock _sync = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, IVideoFramePresenter> _presenters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PreviewRun> _runs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _lastStarted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _retryAfter = new(StringComparer.Ordinal);
    private readonly HashSet<(string Source, string Stage)> _reportedFailures = [];

    private readonly int _maximumCaptures = maximumConcurrentCaptures is >= 1 and <= 4
        ? maximumConcurrentCaptures
        : throw new ArgumentOutOfRangeException(nameof(maximumConcurrentCaptures));

    private LocalCapturePreviewSource[] _sources = [];
    private Task? _worker;
    private Task? _disposeTask;
    private long _sequence;
    private bool _disposed;

    /// <summary>Reconciles visible sources without restarting captures belonging to unchanged cards.</summary>
    public void SetSources(IEnumerable<LocalCapturePreviewSource> sources)
    {
        var next = sources.DistinctBy(source => source.Id).ToArray();
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_sources.SequenceEqual(next)) return;
            _sources = next;
            foreach (var run in _runs.Values.Where(run =>
                         !next.Any(source => source.Id == run.Source.Id && source.Source == run.Source.Source)))
                run.Cancellation.Cancel();
            _worker ??= Task.Run(PumpAsync);
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                PreviewRun[] completed;
                lock (_sync)
                {
                    completed = [.. _runs.Values.Where(run => run.Task.IsCompleted)];
                }

                foreach (var run in completed)
                {
                    await run.Task.ConfigureAwait(false);
                    lock (_sync)
                    {
                        _runs.Remove(run.Source.Id);
                        _retryAfter[run.Source.Id] = DateTime.UtcNow.AddSeconds(run.Failed ? 2 : 0);
                    }

                    run.Cancellation.Dispose();
                }

                string[] retired;
                lock (_sync)
                // Failed captures may never create a presenter, but still own scheduling state.
                {
                    retired = [.. _lastStarted.Keys
                        .Where(id => _sources.All(source => source.Id != id) && !_runs.ContainsKey(id))];
                }

                foreach (var id in retired)
                {
                    IVideoFramePresenter? presenter;
                    lock (_sync)
                    {
                        _presenters.Remove(id, out presenter);
                        _lastStarted.Remove(id);
                        _retryAfter.Remove(id);
                        _reportedFailures.RemoveWhere(failure => failure.Source == id);
                    }

                    if (presenter is not null) await DisposePresenterAsync(presenter).ConfigureAwait(false);
                }

                lock (_sync)
                {
                    foreach (var source in _sources.Where(source => !_runs.ContainsKey(source.Id) &&
                                                                    _retryAfter.GetValueOrDefault(source.Id) <=
                                                                    DateTime.UtcNow)
                                 .OrderByDescending(source => source.IsSelected)
                                 .ThenBy(source => _lastStarted.GetValueOrDefault(source.Id)))
                    {
                        if (_runs.Count >= _maximumCaptures) break;
                        var hadCaptureFailure = _reportedFailures.Contains((source.Id, "Capture")) ||
                                                _reportedFailures.Contains((source.Id, "CaptureTimeout"));
                        var run = new PreviewRun(source, hadCaptureFailure, _lifetime.Token);
                        _runs.Add(source.Id, run);
                        _lastStarted[source.Id] = ++_sequence;
                        run.Task = Task.Run(() => PreviewAsync(run));
                    }
                }

                await Task.Delay(50, _lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        finally
        {
            PreviewRun[] runs;
            lock (_sync)
            {
                runs = [.. _runs.Values];
                foreach (var run in runs) run.Cancellation.Cancel();
            }

            await Task.WhenAll(runs.Select(run => run.Task)).ConfigureAwait(false);
            foreach (var run in runs) run.Cancellation.Dispose();
            IVideoFramePresenter[] presenters;
            lock (_sync)
            {
                presenters = [.. _presenters.Values];
                _presenters.Clear();
                _runs.Clear();
                _lastStarted.Clear();
                _retryAfter.Clear();
            }

            foreach (var presenter in presenters) await DisposePresenterAsync(presenter).ConfigureAwait(false);
        }
    }

    private async Task PreviewAsync(PreviewRun run)
    {
        var source = run.Source;
        var cancellationToken = run.Cancellation.Token;
        IVideoCapture? capture = null;
        IVideoFramePresenter? presenter = null;
        var hasFrame = false;
        var rotating = false;
        try
        {
            // Slow initialization gets a full deadline instead of being cancelled
            // every two seconds by an unrelated source's rotating batch.
            run.Cancellation.CancelAfter(TimeSpan.FromSeconds(8));
            cancellationToken.ThrowIfCancellationRequested();
            capture = captureFactory(source.Source);
            switch (capture)
            {
                case ICaptureCapabilityProvider { Capability.Support: not CaptureSupport.Supported }:
                    throw new PlatformNotSupportedException("Local preview capture is unavailable.");
                case ILocalVideoPreviewCapture previewCapture:
                    previewCapture.ValidatePreviewSource(source.Id, cancellationToken);
                    break;
                default:
                    var available = await capture.GetSourcesAsync(cancellationToken).ConfigureAwait(false);
                    if (available.All(item => item.Id != source.Id)) throw new VideoCaptureSourceClosedException();
                    if (capture is IScreenCaptureProfileControl profile)
                        await profile.ConfigureAsync(source.Id, new MediaVideoFormat(320, 180, 5), cancellationToken)
                            .ConfigureAwait(false);
                    break;
            }
            lock (_sync)
            {
                if (!_presenters.TryGetValue(source.Id, out presenter))
                    _presenters[source.Id] = presenter = presenterFactory(source.Id);
            }

            await foreach (var frame in capture.CaptureAsync(source.Id, cancellationToken).ConfigureAwait(false))
                using (frame)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var preview = VideoFrameScaler.FitWithin(frame, 320, 180);
                    try
                    {
                        await presenter.PresentAsync(preview, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (!ReferenceEquals(frame, preview)) preview.Dispose();
                    }

                    bool needsRotation;
                    lock (_sync)
                    {
                        needsRotation = _sources.Length > _maximumCaptures &&
                                        !_sources.Any(item => item.Id == source.Id && item.IsSelected);
                    }

                    switch (needsRotation, rotating)
                    {
                        case (true, false):
                            rotating = true;
                            run.Cancellation.CancelAfter(TimeSpan.FromSeconds(2));
                            break;
                        case (false, _):
                            rotating = false;
                            run.Cancellation.CancelAfter(TimeSpan.FromSeconds(8));
                            break;
                    }

                    if (hasFrame) continue;
                    stateChanged(new LocalCapturePreviewState(source.Id, false));
                    hasFrame = true;
                    if (run.CaptureFailureReported) ClearCaptureFailures(source.Id);
                }

            if (!cancellationToken.IsCancellationRequested)
                run.Failed = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            lock (_sync)
            {
                run.Failed = !_lifetime.IsCancellationRequested && _sources.Any(item => item.Id == source.Id) &&
                             (!hasFrame || !rotating);
            }

            if (run.Failed)
                ReportPreviewFailure(source.Id,
                    new TimeoutException("The local preview did not produce a frame."), "CaptureTimeout");
        }
        catch (VideoCaptureSourceClosedException)
        {
            run.Failed = true;
        }
        catch (NotSupportedException)
        {
            run.Failed = true;
        }
        catch (Exception exception)
        {
            run.Failed = true;
            ReportPreviewFailure(source.Id, exception, "Capture");
        }
        finally
        {
            if (run.Failed)
            {
                try
                {
                    stateChanged(new LocalCapturePreviewState(source.Id, true));
                }
                catch (Exception exception)
                {
                    /* A broken status callback cannot skip native capture cleanup. */
                    ReportPreviewFailure(source.Id, exception, "StatusUpdate");
                }

                if (presenter is not null)
                    try
                    {
                        await presenter.ClearAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        /* A broken presenter cannot terminate previews of other sources. */
                        ReportPreviewFailure(source.Id, exception, "PresenterClear");
                    }
            }

            if (capture is not null)
                try
                {
                    await capture.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    /* A broken owner cannot terminate previews of other sources. */
                    ReportPreviewFailure(source.Id, exception, "CaptureDispose");
                }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (_disposeTask is not null) return new ValueTask(_disposeTask);
            _disposed = true;
            _lifetime.Cancel();
            return new ValueTask(_disposeTask = FinishAsync());
        }
    }

    private async Task FinishAsync()
    {
        try
        {
            if (_worker is not null) await _worker.ConfigureAwait(false);
        }
        finally
        {
            _lifetime.Dispose();
        }
    }

    private static async Task DisposePresenterAsync(IVideoFramePresenter presenter)
    {
        try
        {
            await presenter.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            ClientFailureDiagnostics.Record(error, "Media.LocalCapturePreview",
                stage: "PresenterDispose", failureCode: "PreviewCleanupFailed");
        }
    }

    private void ReportPreviewFailure(string sourceId, Exception exception, string stage)
    {
        lock (_sync)
        {
            if (!_reportedFailures.Add((sourceId, stage))) return;
        }

        ClientFailureDiagnostics.Record(exception, "Media.LocalCapturePreview",
            stage: stage, failureCode: "PreviewUnavailable");
    }

    private void ClearCaptureFailures(string sourceId)
    {
        lock (_sync)
        {
            _reportedFailures.Remove((sourceId, "Capture"));
            _reportedFailures.Remove((sourceId, "CaptureTimeout"));
        }
    }

    /// <summary>Owns the deadline and native lifetime of one source independently of other previews.</summary>
    private sealed class PreviewRun(LocalCapturePreviewSource source, bool captureFailureReported,
        CancellationToken cancellationToken)
    {
        public LocalCapturePreviewSource Source { get; } = source;

        public CancellationTokenSource Cancellation { get; } =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        public Task Task { get; set; } = Task.CompletedTask;
        public bool Failed { get; set; }
        public bool CaptureFailureReported { get; } = captureFailureReported;
    }
}
