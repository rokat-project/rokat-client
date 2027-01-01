using System.Buffers;
using System.Diagnostics;
using Rokat.Media.Capture;

namespace Rokat.Media.Audio;

/// <summary>Records at most three minutes on a worker and encodes an owned local draft after capture stops.</summary>
public sealed class VoiceMessageRecorder(
    IVoiceMessageEncoder encoder,
    string draftDirectory,
    Func<IMicrophoneCapture>? createMicrophone = null) : IAsyncDisposable
{
    public const int MaximumDurationSeconds = 180;
    public const int MaximumSizeBytes = 5 * 1024 * 1024;
    private const int SampleRate = 48_000;
    private const int MaximumSamples = SampleRate * MaximumDurationSeconds;
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _abort = new();
    private readonly Lock _sync = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _captureCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<VoiceMessageDraft>? _worker;
    private int _recording;
    private int _disposed;
    private long _startedAt;
    private long _sampleCount;
    private float _level;
    private VoiceMessageDraft? _draft;

    public bool IsRecording => Volatile.Read(ref _recording) != 0;
    public double Level => Volatile.Read(ref _level);

    public TimeSpan Elapsed => Interlocked.Read(ref _startedAt) is var started && started != 0 && IsRecording
        ? TimeSpan.FromSeconds(Math.Min(MaximumDurationSeconds, Stopwatch.GetElapsedTime(started).TotalSeconds))
        : TimeSpan.FromSeconds(Interlocked.Read(ref _sampleCount) / (double)SampleRate);

    public Task<VoiceMessageDraft> Completion => _worker ??
                                                 Task.FromException<VoiceMessageDraft>(
                                                     new InvalidOperationException("Recording has not started."));

    public Task CaptureCompleted => _captureCompleted.Task;

    public async Task StartAsync(string inputId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputId);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            if (_worker is not null) throw new InvalidOperationException("This recording has already started.");
            cancellationToken.ThrowIfCancellationRequested();
            // The worker must run cleanup even if cancellation arrives before scheduling.
            _worker = Task.Run(() => RunAsync(inputId, cancellationToken), CancellationToken.None);
        }

        try
        {
            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Stops capture and waits for encoding. The recording observer owns the draft returned by Completion.</summary>
    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task<VoiceMessageDraft> worker;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            worker = _worker ?? throw new InvalidOperationException("Recording has not started.");
            _stop.Cancel();
        }

        await worker.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task CancelAsync()
    {
        Task<VoiceMessageDraft>? worker;
        lock (_sync)
        {
            if (_disposed == 2) return;
            _abort.Cancel();
            _stop.Cancel();
            worker = _worker;
        }

        if (worker is not null)
            try
            {
                (await worker.ConfigureAwait(false)).Dispose();
            }
            catch (Exception)
            {
                /* Cancellation still releases all capture and temporary-file owners. */
            }

        Interlocked.Exchange(ref _draft, null)?.Dispose();
    }

    private async Task<VoiceMessageDraft> RunAsync(string inputId, CancellationToken cancellationToken)
    {
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _abort.Token);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(abort.Token, _stop.Token);
        string? wavePath = null;
        string? outputPath = null;
        var completed = false;
        try
        {
            Directory.CreateDirectory(draftDirectory);
            RemoveAbandonedDrafts();
            var id = Guid.NewGuid().ToString("N");
            wavePath = Path.Combine(draftDirectory, $"voice-{id}.wav");
            outputPath = Path.Combine(draftDirectory, $"voice-{id}.ogg");
            await using (var wave = new FileStream(wavePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                             64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                wave.SetLength(44);
                wave.Position = 44;
                try
                {
                    await using var microphone = createMicrophone?.Invoke() ?? new MiniAudioMicrophoneCapture();
                    await foreach (var frame in microphone.CaptureAsync(inputId, stop.Token).ConfigureAwait(false))
                        using (frame)
                        {
                            if (frame.SampleRate != SampleRate || frame.Channels != 1)
                                throw new InvalidDataException("Voice recording requires 48 kHz mono capture.");
                            if (Interlocked.Read(ref _startedAt) == 0)
                            {
                                Interlocked.Exchange(ref _startedAt, Stopwatch.GetTimestamp());
                                _stop.CancelAfter(TimeSpan.FromSeconds(MaximumDurationSeconds));
                                Volatile.Write(ref _recording, 1);
                            }

                            var count = (int)Math.Min(frame.Samples.Length,
                                MaximumSamples - Interlocked.Read(ref _sampleCount));
                            if (count > 0)
                            {
                                var bytes = ArrayPool<byte>.Shared.Rent(count * 2);
                                try
                                {
                                    ConvertSamples(frame.Samples.Span[..count], bytes.AsSpan(0, count * 2));
                                    await wave.WriteAsync(bytes.AsMemory(0, count * 2), abort.Token)
                                        .ConfigureAwait(false);
                                    Interlocked.Add(ref _sampleCount, count);
                                }
                                finally
                                {
                                    ArrayPool<byte>.Shared.Return(bytes, true);
                                }

                                _ready.TrySetResult();
                            }

                            if (Interlocked.Read(ref _sampleCount) >= MaximumSamples) break;
                        }

                    if (!stop.IsCancellationRequested && Interlocked.Read(ref _sampleCount) < MaximumSamples)
                        throw new IOException("Microphone capture ended unexpectedly.");
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested && !abort.IsCancellationRequested)
                {
                }
                finally
                {
                    Volatile.Write(ref _recording, 0);
                    Volatile.Write(ref _level, 0);
                    _captureCompleted.TrySetResult();
                }

                abort.Token.ThrowIfCancellationRequested();
                if (Interlocked.Read(ref _sampleCount) == 0)
                    throw new InvalidDataException("The voice recording is empty.");
                WriteWaveHeader(wave, checked((int)Interlocked.Read(ref _sampleCount) * 2));
                await wave.FlushAsync(abort.Token).ConfigureAwait(false);
            }

            await encoder.EncodeAsync(wavePath, outputPath, abort.Token).ConfigureAwait(false);
            abort.Token.ThrowIfCancellationRequested();
            var size = new FileInfo(outputPath).Length;
            if (size is <= 0 or > MaximumSizeBytes)
                throw new InvalidDataException("The encoded voice message exceeds its file limit.");
            var draft = new VoiceMessageDraft(outputPath,
                TimeSpan.FromSeconds(Interlocked.Read(ref _sampleCount) / (double)SampleRate), size);
            Volatile.Write(ref _draft, draft);
            completed = true;
            return draft;
        }
        catch (OperationCanceledException)
        {
            _ready.TrySetCanceled(abort.Token);
            throw;
        }
        catch (Exception error)
        {
            _ready.TrySetException(error);
            throw;
        }
        finally
        {
            Volatile.Write(ref _recording, 0);
            Volatile.Write(ref _level, 0);
            _captureCompleted.TrySetResult();
            DeleteTemporaryFile(wavePath);
            if (!completed) DeleteTemporaryFile(outputPath);
        }
    }

    private void ConvertSamples(ReadOnlySpan<float> samples, Span<byte> destination)
    {
        Pcm16Converter.ToLittleEndian(samples, destination);
        var peak = 0f;
        foreach (var value in samples)
        {
            var sample = float.IsFinite(value) ? Math.Clamp(value, -1f, 1f) : 0f;
            peak = Math.Max(peak, Math.Abs(sample));
        }

        Volatile.Write(ref _level, peak > 0.001f ? Math.Clamp((20 * MathF.Log10(peak) + 60) / 60, 0, 1) : 0);
    }

    private static void WriteWaveHeader(Stream stream, int byteCount)
    {
        stream.Position = 0;
        using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true);
        writer.Write("RIFF"u8);
        writer.Write(36 + byteCount);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(SampleRate);
        writer.Write(SampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(byteCount);
    }

    private void RemoveAbandonedDrafts()
    {
        var threshold = DateTime.UtcNow.AddDays(-1);
        foreach (var path in EnumerateDrafts(draftDirectory))
            if (File.GetLastWriteTimeUtc(path) < threshold)
                DeleteTemporaryFile(path);
    }

    /// <summary>Removes recorder-owned leftovers during application startup, before any new drafts are created.</summary>
    public static void CleanupAbandonedDrafts(string directory)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var path in EnumerateDrafts(directory)) DeleteTemporaryFile(path);
    }

    private static IEnumerable<string> EnumerateDrafts(string directory)
    {
        return Directory.EnumerateFiles(directory, "voice-*", SearchOption.TopDirectoryOnly).Where(path =>
        {
            var name = Path.GetFileNameWithoutExtension(path);
            return name.Length == 38 && Guid.TryParseExact(name.AsSpan(6), "N", out _) &&
                   Path.GetExtension(path) is ".wav" or ".ogg";
        });
    }

    private static void DeleteTemporaryFile(string? path)
    {
        if (path is null) return;
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task<VoiceMessageDraft>? worker;
        lock (_sync)
        {
            if (_disposed != 0) return;
            _disposed = 1;
            // A completed draft belongs to the caller; disposing capture must not remove a preview.
            if (_worker is { IsCompleted: false }) _abort.Cancel();
            _stop.Cancel();
            worker = _worker;
        }

        // The recording caller owns the result and any failure. Disposal waits only for capture to stop.
        if (worker is not null)
            await ((Task)worker).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        lock (_sync)
        {
            _disposed = 2;
            _stop.Dispose();
            _abort.Dispose();
        }
    }
}
