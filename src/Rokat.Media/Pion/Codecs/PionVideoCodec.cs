using System.Diagnostics;
using System.Runtime.CompilerServices;
using Rokat.Media.Diagnostics;
using Rokat.Media.Frames;
using Rokat.Media.Pion.Diagnostics;
using Rokat.Media.Video;

namespace Rokat.Media.Pion.Codecs;

/// <summary>Encodes publications and decodes subscriptions using a separate native context for each track.</summary>
internal sealed class PionVideoCodec(string libraryPath)
{
    private static readonly TimeSpan CameraKeyframeInterval = TimeSpan.FromSeconds(2);
    private const int DefaultFps = 10;
    private const int EncodeFrameBudgetExceeded = -2; // ROKAT_VIDEO_ENCODE_BUDGET_REJECTED
    private readonly Lazy<Task<ScreenEncoderCapabilities>> _capabilities = new(() =>
        Task.Run(() => PionVideoNative.Load(libraryPath).ProbeScreenEncoders()));

    public Task<ScreenEncoderCapabilities> GetScreenEncoderCapabilitiesAsync() => _capabilities.Value;

    public void ValidateRuntime() => PionVideoNative.Load(libraryPath);

    public async Task EncodeAsync(IAsyncEnumerable<VideoFrame> frames, MediaVideoFormat format, bool scalable,
        Func<int> getDemandRevision, Func<(int Fps, int BitrateKbps)> getTarget, Action<int, MediaVideoDisplaySize> setCaptureTarget,
        Func<string?> takeKeyframeRequest,
        Func<PionScalableFrame, int, int, Task> send, PionScreenMeasurements? measurements,
        bool directScreen, CancellationToken ct)
    {
        format.Validate();
        var native = PionVideoNative.Load(libraryPath);
        nint encoder = 0;
        var nominalFps = format.FramesPerSecond ?? DefaultFps;
        var activeFps = 0;
        var activeBitrateKbps = 0;
        var usesOpenH264 = false;
        var usesLibaomScreen = false;
        var input = default((int Width, int Height, VideoPixelFormat Format));
        var output = (format.Width, format.Height);
        var cadence = new VideoFrameCadence();
        var resolution = scalable ? null : new PionScreenResolution();
        var quality = scalable ? null : new PionScreenQualityConvergence(format.Codec);
        PionScreenNetworkAdaptation? adaptation = null;
        var demandRevision = -1;
        VideoFrame? previousScreenFrame = null;
        long nextAv1KeyframeHeadroom = 0;
        long lastCameraKeyframe = 0;
        long encodeRecoveryWindowStarted = 0;
        var encodeRecoveryAttempts = 0;
        var pendingKeyframeReason = "firstFrame";
        try
        {
            await foreach (var frame in frames.WithCancellation(ct).ConfigureAwait(false))
            {
                int packetCount;
                uint encodeMicroseconds;
                uint captureRtpTime;
                string? keyframeReason;
                bool repeated;
                bool usedKeyframeHeadroom;
                int pacingKbps;
                (int Fps, int BitrateKbps) target;
                using (frame)
                {
                    ct.ThrowIfCancellationRequested();
                    var revision = getDemandRevision();
                    if ((revision & 1) == 0)
                    {
                        previousScreenFrame = null;
                        pendingKeyframeReason ??= "demandResumed";
                        continue;
                    }

                    target = getTarget();
                    pacingKbps = target.BitrateKbps;
                    var motionKbps = measurements?.ReceiverReferenceKbps ?? 0;
                    var feedback = measurements?.Feedback;
                    if (resolution is not null)
                    {
                        if (adaptation is null || revision != demandRevision)
                        {
                            demandRevision = revision;
                            adaptation = new PionScreenNetworkAdaptation(format.TargetBitrateKbps!.Value,
                                room: !directScreen);
                            resolution = new PionScreenResolution();
                            cadence = default;
                            previousScreenFrame = null;
                            pendingKeyframeReason ??= "demandResumed";
                        }

                        adaptation.Update(target.BitrateKbps, motionKbps, feedback,
                            Stopwatch.GetTimestamp());
                        var profile = adaptation.GetProfile(target.Fps);
                        resolution.NetworkResolutionLevel = profile.ResolutionLevel;
                        target.Fps = resolution.GetFrameRate(profile.Fps);
                        pacingKbps = Math.Min(pacingKbps, adaptation.BitrateKbps);
                        target.BitrateKbps = adaptation.GetEncoderBitrate(pacingKbps, activeBitrateKbps);
                        measurements!.RecordTargetFps(target.Fps);
                        var ceiling = resolution.GetCaptureCeiling(format);
                        setCaptureTarget(target.Fps, new MediaVideoDisplaySize(ceiling.Width, ceiling.Height));
                    }

                    var requested = takeKeyframeRequest();
                    if (!scalable && requested is not null && pendingKeyframeReason is not null)
                        ScreenKeyframeDiagnostics.Record("coalesced", requested);
                    pendingKeyframeReason ??= requested;
                    // Capture-paced frames already passed this gate before readback. Other sources
                    // and queued frames from a faster cadence still need the publication gate.
                    if (frame.CaptureCadenceFps is { } captureFps && captureFps <= target.Fps)
                        cadence = default;
                    else if (!cadence.TryTake(frame.Timestamp, target.Fps) &&
                             (scalable || pendingKeyframeReason is null))
                    {
                        measurements?.RecordCadenceSkip();
                        continue;
                    }

                    PackedVideoFrameGeometry.Validate(frame.Width, frame.Height, frame.Stride, frame.Format,
                        frame.Pixels.Length);
                    var geometry = (frame.Width, frame.Height, frame.Format);
                    var desiredSize = resolution?.Get(format, frame.Width, frame.Height) ??
                                      (format.Width, format.Height);
                    var geometryChanged = input != geometry || output != desiredSize;
                    if (scalable && encoder != 0 && geometryChanged)
                        throw new InvalidDataException("Capture geometry changed during Pion publication.");
                    var useBudgetCadence = resolution is { UsesFrameBudgetCadence: true };
                    var encoderFps = usesOpenH264 || format is { Codec: MediaVideoCodec.H264, UseCpuScreenProcessing: true }
                        ? target.Fps : nominalFps;
                    if (usesLibaomScreen && resolution is not null)
                        encoderFps = resolution.GetLibaomFrameRate(target.Fps, nominalFps);
                    if (!scalable && encoder != 0 && !geometryChanged &&
                        (encoderFps != activeFps || target.BitrateKbps != activeBitrateKbps))
                    {
                        var update = native.ResetRate(encoder, encoderFps, target.BitrateKbps);
                        if (update != PionVideoRateUpdate.Failed)
                        {
                            activeFps = encoderFps;
                            activeBitrateKbps = target.BitrateKbps;
                            measurements?.RecordEncoderConfiguration(activeBitrateKbps, created: false);
                            if (update == PionVideoRateUpdate.KeyframeRequired)
                                pendingKeyframeReason ??= "encoderRateChanged";
                            quality!.RestartRefinement(frame.Timestamp);
                        }
                    }

                    if (encoder == 0 || (!scalable &&
                        (encoderFps != activeFps || target.BitrateKbps != activeBitrateKbps || geometryChanged)))
                    {
                        if (encoder != 0)
                        {
                            pendingKeyframeReason ??= geometryChanged ? "geometryChanged" : "encoderRateChanged";
                            native.DestroyEncoder(encoder);
                            encoder = 0;
                        }

                        // Keep a software fallback when reopening to apply or restore the budget cadence.
                        var useCpu = format.UseCpuScreenProcessing || (useBudgetCadence && usesOpenH264) ||
                                     (usesLibaomScreen && (useBudgetCadence || activeFps != nominalFps));
                        encoder = native.CreateEncoder(frame, desiredSize, encoderFps, nominalFps, target.BitrateKbps,
                            scalable, useCpu, format.Codec);
                        activeFps = encoderFps;
                        activeBitrateKbps = target.BitrateKbps;
                        previousScreenFrame = null;
                        measurements?.RecordEncoderConfiguration(activeBitrateKbps, created: true);
                        input = geometry;
                        output = desiredSize;
                        resolution?.ResetWindow(Stopwatch.GetTimestamp());
                    }

                    keyframeReason = pendingKeyframeReason;
                    if (scalable && keyframeReason is null &&
                        Stopwatch.GetElapsedTime(lastCameraKeyframe) >= CameraKeyframeInterval)
                        keyframeReason = "periodic";
                    var forceKeyframe = keyframeReason is not null;
                    repeated = previousScreenFrame is not null && previousScreenFrame.SharesPixelsWith(frame);
                    if (quality is not null && !quality.ShouldEncode(frame.Timestamp, repeated, forceKeyframe))
                    {
                        measurements?.RecordStaticSkip();
                        continue;
                    }

                    var ticks = frame.Timestamp.Ticks;
                    captureRtpTime = unchecked((uint)(ticks / 1000 * 9 + ticks % 1000 * 9 / 1000));
                    var started = scalable && measurements is null ? 0 : Stopwatch.GetTimestamp();
                    var keyframeSizeLimit = adaptation is not null && format.Codec == MediaVideoCodec.Av1 &&
                                            started >= nextAv1KeyframeHeadroom
                        ? adaptation.GetKeyframeSizeLimit(pacingKbps, feedback, started) : 0;
                    packetCount = native.Encode(encoder, frame, forceKeyframe, repeated, keyframeSizeLimit,
                        out usedKeyframeHeadroom);
                    if (usedKeyframeHeadroom)
                        nextAv1KeyframeHeadroom = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
                    var implementation = measurements is not null || format.Codec == MediaVideoCodec.H264
                        ? native.GetEncoderImplementation(encoder) : null;
                    usesOpenH264 = implementation == "libopenh264";
                    usesLibaomScreen = !scalable && implementation == "libaom-av1";
                    if (packetCount == EncodeFrameBudgetExceeded && resolution is not null)
                    {
                        var adjustment = resolution.RejectFrameSize(format, output, encoderFps, target.Fps,
                            Stopwatch.GetTimestamp(), usesOpenH264);
                        var reason = adjustment switch
                        {
                            PionScreenResolution.FrameBudgetAdjustment.LowerFps => "frameSizeBudgetLowerFps",
                            PionScreenResolution.FrameBudgetAdjustment.LowerResolution =>
                                "frameSizeBudgetLowerResolution",
                            _ => "frameSizeBudget"
                        };
                        previousScreenFrame = null;
                        pendingKeyframeReason = "frameSizeBudget";
                        measurements?.RecordEncoderSkip();
                        ScreenKeyframeDiagnostics.Record("budgetRejected", reason,
                            captureRtpTime: captureRtpTime, encoderBackend: implementation);
                        continue;
                    }

                    if (usesOpenH264 && packetCount == 0)
                    {
                        // OpenH264 may accept a frame and intentionally skip emission. Keep the
                        // pending IDR request and pixel identity until a packet is actually sent.
                        measurements?.RecordEncoderSkip();
                        continue;
                    }
                    var expectedPacketCount = scalable ? 3 : 1;
                    if (packetCount != expectedPacketCount)
                    {
                        if (scalable)
                            throw new IOException("The native AV1 encoder did not produce the expected video layers.");

                        var failure = native.GetEncodeFailure(encoder, packetCount, expectedPacketCount);
                        ScreenKeyframeDiagnostics.Record("nativeEncodeFailure", failure.Reason,
                            captureRtpTime: captureRtpTime, encoderBackend: failure.Backend,
                            nativeStatus: failure.NativeStatus);

                        var now = Stopwatch.GetTimestamp();
                        if (encodeRecoveryWindowStarted == 0 ||
                            Stopwatch.GetElapsedTime(encodeRecoveryWindowStarted, now) > TimeSpan.FromSeconds(30))
                        {
                            encodeRecoveryWindowStarted = now;
                            encodeRecoveryAttempts = 0;
                        }

                        encodeRecoveryAttempts++;
                        if (encodeRecoveryAttempts >= 3)
                        {
                            ScreenKeyframeDiagnostics.Record("nativeEncodeFailure", "encoderRetryExhausted",
                                captureRtpTime: captureRtpTime, encoderBackend: failure.Backend,
                                nativeStatus: failure.NativeStatus);
                            throw new IOException($"Native {format.Codec} encoder recovery limit reached after " +
                                                  $"{encodeRecoveryAttempts} failures in 30 seconds. " +
                                                  $"Failure={failure.Reason}; NativeStatus={failure.NativeStatus}; " +
                                                  $"Backend={failure.Backend}.");
                        }

                        native.DestroyEncoder(encoder);
                        encoder = 0;
                        activeBitrateKbps = 0;
                        activeFps = 0;
                        previousScreenFrame = null;
                        pendingKeyframeReason = "nativeRecovery";
                        continue;
                    }

                    encodeMicroseconds = measurements?.RecordProcessedFrame(started) ?? 0;
                    if (resolution is not null)
                    {
                        var ended = Stopwatch.GetTimestamp();
                        resolution.ObserveWithinFrameBudget(nominalFps, ended, repeated, forceKeyframe, usesOpenH264);
                        if (!forceKeyframe && !repeated) resolution.Observe(format, target.Fps, started, ended);
                    }

                    if (implementation is not null) measurements?.RecordEncoder(implementation);
                    measurements?.RecordResolution(output.Width, output.Height);
                }

                for (byte spatial = 0; spatial < packetCount; spatial++)
                {
                    ct.ThrowIfCancellationRequested();
                    var packet = native.ReadPacket(encoder, spatial, screen: !scalable) with
                    {
                        EncodeMicroseconds = encodeMicroseconds,
                        CaptureRtpTime = captureRtpTime,
                        Width = output.Width,
                        Height = output.Height
                    };
                    var isKeyframe = (packet.Flags & 1) != 0;
                    if (quality is not null)
                    {
                        // Timestamp and pixel identity remain available after releasing the pixel lease.
                        quality.ObserveEncoded(frame.Timestamp, native.GetLastQuantizer(encoder), repeated, isKeyframe);
                        previousScreenFrame = frame;
                    }

                    if (spatial == 0 && isKeyframe)
                    {
                        if (scalable) lastCameraKeyframe = Stopwatch.GetTimestamp();
                        pendingKeyframeReason = null;
                        if (!scalable)
                        {
                            var recovery = native.TakeEncoderRecovery(encoder);
                            if (recovery is { } recovered)
                            {
                                ScreenKeyframeDiagnostics.Record("nativeEncodeFailure", recovered.Reason,
                                    captureRtpTime: captureRtpTime, encoderBackend: recovered.Backend,
                                    nativeStatus: recovered.NativeStatus);
                                keyframeReason ??= "encoderBackendRecovery";
                            }

                            if (usedKeyframeHeadroom)
                                ScreenKeyframeDiagnostics.Record("headroomUsed", "frameSizeBudget",
                                    captureRtpTime: captureRtpTime, encoderBackend: "libaom-av1");
                            ScreenKeyframeDiagnostics.Record("encoded", keyframeReason ?? "encoderGenerated",
                                captureRtpTime: captureRtpTime);
                            // Feedback received while encoding is already served by this still-unsent frame.
                            if (takeKeyframeRequest() is { } duringEncode)
                                ScreenKeyframeDiagnostics.Record("coalesced", duringEncode,
                                    captureRtpTime: captureRtpTime);
                        }
                    }

                    await send(packet, target.Fps, pacingKbps).ConfigureAwait(false);
                    measurements?.RecordEncodedFrame(packet.Length);
                }
            }
        }
        finally
        {
            if (encoder != 0) native.DestroyEncoder(encoder);
        }
    }

    public async IAsyncEnumerable<VideoFrame> DecodeAsync(IAsyncEnumerable<ReadOnlyMemory<byte>> frames, MediaVideoFormat sourceFormat,
        MediaVideoFormat format, bool screen, PionScreenMeasurements? measurements, PionVideoDecodeRecovery? videoRecovery,
        [EnumeratorCancellation] CancellationToken ct)
    {
        format.Validate();
        sourceFormat.Validate();
        var maxPixels = checked(((sourceFormat.Width + 63) & ~63) * ((sourceFormat.Height + 63) & ~63));

        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        ct.ThrowIfCancellationRequested();
        var native = PionVideoNative.Load(libraryPath);
        using var framePool = new VideoFrameMemoryPool();
        var decoder = native.CreateDecoder(format, maxPixels);
        var headerLength = screen ? 3 : videoRecovery is null ? 1 : 2;
        try
        {
            await foreach (var packet in frames.WithCancellation(ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                // Recoverable video samples carry a keyframe marker after the bridge slot byte.
                if (packet.Length <= headerLength) continue;
                if (videoRecovery is not null)
                {
                    if (!videoRecovery.TryAccept(packet.Span[1] == 1, out var resetDecoder))
                    {
                        measurements?.RecordDecodeRecoverySkip();
                        await videoRecovery.RequestKeyframeAsync(ct).ConfigureAwait(false);
                        continue;
                    }

                    if (resetDecoder)
                    {
                        native.DestroyDecoder(decoder);
                        decoder = 0;
                        decoder = native.CreateDecoder(format, maxPixels);
                    }
                }

                var started = measurements is null ? 0 : Stopwatch.GetTimestamp();
                var invalidData = !native.TrySubmit(decoder, packet.Span[headerLength..]);
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    // FFmpeg can reject a sample either on submission or while draining the decoder.
                    if (invalidData && videoRecovery is not null)
                    {
                        measurements?.RecordDecodeRecoverySkip();
                        await videoRecovery.RequestKeyframeAsync(ct).ConfigureAwait(false);
                        break;
                    }

                    var frame = native.ReadFrame(decoder, framePool, out var sourceSize, out invalidData);
                    if (invalidData) continue;
                    if (frame is null) break;

                    measurements?.RecordResolution(sourceSize.Width, sourceSize.Height);
                    measurements?.RecordProcessedFrame(started);
                    yield return frame;
                    if (measurements is not null) started = Stopwatch.GetTimestamp();
                }
            }
        }
        finally
        {
            if (decoder != 0) native.DestroyDecoder(decoder);
        }
    }
}

/// <summary>Borrows an encoded packet until the next encode or destruction of its publication's encoder.</summary>
internal readonly record struct PionScalableFrame(byte Spatial, byte Temporal, byte Flags, nint Address, int Length,
    uint EncodeMicroseconds = 0, uint CaptureRtpTime = 0, int Width = 0, int Height = 0);
