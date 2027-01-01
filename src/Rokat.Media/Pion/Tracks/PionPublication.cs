using System.Text.Json;
using Rokat.Contracts.Media;
using Rokat.Media.Frames;
using Rokat.Media.Pion.Codecs;
using Rokat.Media.Pion.Diagnostics;
using Rokat.Media.Pion.Transport;
using Rokat.Media.Video;

namespace Rokat.Media.Pion.Tracks;

/// <summary>Owns a local publication worker, its transmit gate and its shutdown completion.</summary>
internal sealed class PionPublication(MediaTrackSource source, string trackName,
    Func<Task> onCompleted, MediaVideoFormat? diagnosticFormat, Action? microphoneMuteChanged,
    CancellationToken lifetime, Guid? screenPreviewId = null)
    : IMediaPublication, IMediaPublicationStatus, IMediaPublicationMuteControl, IMediaPublicationVideoDemand
{
    private readonly Lock _sync = new();
    private int _muted = -1;
    // Odd revisions have an active viewer. A revision also detects off/on between capture frames.
    private int _videoDemandRevision = 1;
    private ScreenCaptureTarget? _captureTarget;
    private readonly PionScreenPreviewSender? _previews = screenPreviewId is { } id
        ? new PionScreenPreviewSender(id) : null;
    private bool _pumpEnded;
    private Task? _stopTask;

    public Task Completion { get; private set; } = Task.CompletedTask;
    public MediaTrackSource Source { get; } = source;
    public string TrackName { get; } = trackName;
    private readonly CancellationTokenSource _lifetime = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
    public PionScreenMeasurements? ScreenMeasurements { get; } =
        diagnosticFormat is null ? null : new PionScreenMeasurements(diagnosticFormat);
    public bool IsPumping => !_lifetime.IsCancellationRequested && !Volatile.Read(ref _pumpEnded);
    public Exception? Failure { get; private set; }
    public bool IsVideoRequested => (Volatile.Read(ref _videoDemandRevision) & 1) != 0;
    public bool IsScreenPreviewRequested => _previews?.IsRequested == true;
    public ScreenCaptureTarget? CaptureTarget => Volatile.Read(ref _captureTarget);

    public event EventHandler? VideoDemandChanged;

    public void RequestScreenPreview(Guid id, long epoch) => _previews?.Request(id, epoch);

    public bool? MicrophoneMuted => Volatile.Read(ref _muted) switch
    {
        0 => false,
        1 => true,
        _ => null
    };

    public void SetMuted(bool muted)
    {
        var state = muted ? 1 : 0;
        if (Interlocked.Exchange(ref _muted, state) != state) microphoneMuteChanged?.Invoke();
    }

    public void SetVideoDemand(bool requested)
    {
        lock (_sync)
        {
            if (IsVideoRequested == requested) return;
            Interlocked.Increment(ref _videoDemandRevision);
        }
        VideoDemandChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetCaptureTarget(int fps, MediaVideoDisplaySize size)
    {
        // Only the encoder writes this snapshot. Avoid allocation and notification on steady frames.
        var previous = CaptureTarget;
        if (previous?.FramesPerSecond == fps && previous.Size == size) return;
        Volatile.Write(ref _captureTarget, new ScreenCaptureTarget(fps, size));
        VideoDemandChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Start(Func<CancellationToken, Task> pump) => Completion = Task.Run(async () =>
    {
        PionBridgeClosedException? closure = null;
        try { await pump(_lifetime.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (PionBridgeClosedException error) { closure = error; }
        catch (Exception error) { Failure = error; }
        finally
        {
            Volatile.Write(ref _pumpEnded, true);
            try { await onCompleted().ConfigureAwait(false); }
            // A missing unpublish acknowledgment also closes the transport. Keep the original capture error.
            catch (Exception error) when (lifetime.IsCancellationRequested &&
                                           error is OperationCanceledException or TimeoutException)
            { }
            catch (PionBridgeClosedException error) { closure ??= error; }
            catch (Exception error) { Failure ??= error; }

            // A send may notice the closed bridge before the reader. Unpublish confirms the transport state.
            if (!lifetime.IsCancellationRequested) Failure ??= closure;
        }
    });

    public async Task PumpAudioAsync(PionBridge bridge, PionOpus opus, MediaAudioFormat format,
        IAsyncEnumerable<AudioFrame> frames, Func<MediaAudioTransmitPermit>? transmitPermit, CancellationToken ct)
    {
        var encoder = opus.CreateEncoder(format.Channels, format.TargetBitrateKbps);
        try
        {
            var samples = new float[PionOpus.PacketSamples * format.Channels];
            var bytes = new byte[PionOpus.MaximumPacketBytes];
            var count = 0;
            var revision = default((long?, long?));
            var canSend = IsAllowed;
            await foreach (var frame in frames.WithCancellation(ct).ConfigureAwait(false))
            {
                using (frame)
                {
                    if (frame.SampleRate != format.SampleRate || frame.Channels != format.Channels ||
                        frame.Samples.Length % format.Channels != 0)
                        throw new InvalidDataException("Unexpected PCM format for Pion audio.");
                    var frameRevision = (frame.TransmitPermitRevision, frame.TransmitPermitBindingRevision);
                    if (frameRevision != revision)
                    {
                        count = 0;
                        if (Source == MediaTrackSource.Microphone) opus.ResetEncoder(encoder);
                    }
                    revision = frameRevision;
                    if (!IsAllowed()) { count = 0; continue; }
                    var remaining = frame.Samples;
                    while (!remaining.IsEmpty)
                    {
                        ReadOnlyMemory<float> packetSamples;
                        if (count == 0 && remaining.Length >= samples.Length)
                        {
                            packetSamples = remaining[..samples.Length];
                            remaining = remaining[samples.Length..];
                        }
                        else
                        {
                            var take = Math.Min(samples.Length - count, remaining.Length);
                            remaining.Span[..take].CopyTo(samples.AsSpan(count));
                            remaining = remaining[take..];
                            count += take;
                            if (count != samples.Length) continue;
                            count = 0;
                            packetSamples = samples;
                        }
                        var length = opus.Encode(encoder, packetSamples.Span, bytes);
                        var sent = await bridge.SendAsync(Source == MediaTrackSource.ScreenAudio ? (byte)4 : (byte)3,
                            bytes.AsMemory(0, length), ct, canSend).ConfigureAwait(false);
                        if (!sent && Source == MediaTrackSource.Microphone)
                        {
                            // Discard codec history with the frame so Opus cannot send it as later redundancy.
                            opus.ResetEncoder(encoder);
                        }
                    }
                }
            }

            bool IsAllowed()
            {
                if (Volatile.Read(ref _muted) == 1) return false;
                if (transmitPermit is null) return true;
                var permit = transmitPermit();
                return permit.IsAllowed && revision == (permit.Revision, permit.BindingRevision);
            }
        }
        finally
        {
            opus.DestroyEncoder(encoder);
        }
    }

    public async Task PumpVideoAsync(PionBridge bridge, PionVideoCodec video, MediaVideoFormat format,
        IAsyncEnumerable<VideoFrame> frames, Func<(int Fps, int BitrateKbps)> target, Func<string?> takeKeyframeRequest,
        bool directScreen, CancellationToken ct)
    {
        var scalable = Source == MediaTrackSource.Camera;
        if (_previews is not null && frames is ScreenPublicationFrames screen)
            frames = screen.WithPreview(_previews.Sample);
        using var previewLife = _previews is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct);
        var previewWorker = _previews?.RunAsync(() => VideoDemandChanged?.Invoke(this, EventArgs.Empty),
            (frame, token) => SendPreviewAsync(bridge, frame, token), previewLife!.Token);
        try
        {
            await video.EncodeAsync(frames, format, scalable, () => Volatile.Read(ref _videoDemandRevision), target,
                SetCaptureTarget, takeKeyframeRequest, async (packet, fps, bitrateKbps) =>
                {
                    if (scalable)
                    {
                        await bridge.SendCameraFrameAsync(packet, fps, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        var timing = await bridge.SendScreenFrameAsync(packet, fps, bitrateKbps, ct).ConfigureAwait(false);
                        ScreenMeasurements?.RecordBridgeSend(timing);
                    }
                }, ScreenMeasurements, directScreen, ct)
                .ConfigureAwait(false);
        }
        finally
        {
            if (previewWorker is not null)
            {
                await previewLife!.CancelAsync().ConfigureAwait(false);
                await previewWorker.ConfigureAwait(false);
            }
        }
    }

    private static async Task SendPreviewAsync(PionBridge bridge, PionScreenPreviewFrame frame, CancellationToken ct)
    {
        var message = JsonSerializer.SerializeToUtf8Bytes(frame, PionJsonContext.Default.PionScreenPreviewFrame);
        await foreach (var part in ScreenPreviewFragments.SplitPacedAsync(message, ct).ConfigureAwait(false))
            await bridge.SendAsync(2, part, ct).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        lock (_sync) return (_stopTask ??= StopCoreAsync()).WaitAsync(cancellationToken);
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    private async Task StopCoreAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try { await Completion.ConfigureAwait(false); }
        finally { _lifetime.Dispose(); }
    }
}
