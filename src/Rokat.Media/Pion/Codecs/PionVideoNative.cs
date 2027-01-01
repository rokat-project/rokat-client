using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Rokat.Media.Frames;

namespace Rokat.Media.Pion.Codecs;

/// <summary>Loads the Native AOT-compatible Rokat video C ABI and marshals per-track video buffers.</summary>
internal sealed unsafe class PionVideoNative
{
    private const int DecodeInvalidData = -2; // ROKAT_VIDEO_DECODE_INVALID_DATA
    private const int MaxCameraPacketSize = 1024 * 1024;
    private const int MaxScreenPacketSize = 7 * 1024 * 1024;

    private static readonly ConcurrentDictionary<string, Lazy<PionVideoNative>> Libraries =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly delegate* unmanaged[Cdecl]<int, int, int, int, int, int, int, int, int, int, int, nint> _encoderCreate;
    private readonly delegate* unmanaged[Cdecl]<int, int> _encoderHasHardware;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, int, int, int, int, long, int, int*, int> _encoderEncode;
    private readonly delegate* unmanaged[Cdecl]<nint, int> _encoderBackend;
    private readonly delegate* unmanaged[Cdecl]<nint, int*, int*, int> _encoderLastError;
    private readonly delegate* unmanaged[Cdecl]<nint, int*, int*, int> _encoderTakeRecovery;
    private readonly delegate* unmanaged[Cdecl]<nint, int, int, int> _encoderResetRate;
    private readonly delegate* unmanaged[Cdecl]<nint, int> _encoderLastQuantizer;
    private readonly delegate* unmanaged[Cdecl]<nint, int, int*, int*, int*, byte*> _encoderPacket;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _encoderDestroy;
    private readonly delegate* unmanaged[Cdecl]<int, int, int, int, nint> _decoderCreate;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, int, int> _decoderSubmit;
    private readonly delegate* unmanaged[Cdecl]<nint, DecodedPicture*, int> _decoderRead;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, int, int, int> _decoderCopyFrame;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _decoderDestroy;

    public static PionVideoNative Load(string path) => Libraries.GetOrAdd(path,
        static file => new Lazy<PionVideoNative>(() => new PionVideoNative(file))).Value;

    private PionVideoNative(string path)
    {
        // Keep successful loads alive for publication and subscription contexts across sessions.
        var library = OperatingSystem.IsWindows()
            ? NativeLibrary.Load(path, typeof(PionVideoNative).Assembly,
                DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.SafeDirectories)
            : NativeLibrary.Load(path);
        try
        {
            _encoderCreate = (delegate* unmanaged[Cdecl]<int, int, int, int, int, int, int, int, int, int, int, nint>)
                NativeLibrary.GetExport(library, "rokat_video_encoder_open_profile");
            _encoderHasHardware = (delegate* unmanaged[Cdecl]<int, int>)
                NativeLibrary.GetExport(library, "rokat_video_encoder_has_hardware");
            _encoderEncode = (delegate* unmanaged[Cdecl]<nint, byte*, int, int, int, int, long, int, int*, int>)
                NativeLibrary.GetExport(library, "rokat_video_encoder_encode_frame");
            _encoderBackend = (delegate* unmanaged[Cdecl]<nint, int>)
                NativeLibrary.GetExport(library, "rokat_video_encoder_backend");
            _encoderLastError = (delegate* unmanaged[Cdecl]<nint, int*, int*, int>)
                NativeLibrary.GetExport(library, "rokat_video_encoder_last_error");
            _encoderTakeRecovery = (delegate* unmanaged[Cdecl]<nint, int*, int*, int>)
                NativeLibrary.GetExport(library, "rokat_video_encoder_take_recovery");
            _encoderResetRate = (delegate* unmanaged[Cdecl]<nint, int, int, int>)
                NativeLibrary.GetExport(library, "rokat_video_encoder_reset_rate");
            _encoderLastQuantizer = (delegate* unmanaged[Cdecl]<nint, int>)
                NativeLibrary.GetExport(library, "rokat_video_encoder_last_qp");
            _encoderPacket = (delegate* unmanaged[Cdecl]<nint, int, int*, int*, int*, byte*>)
                NativeLibrary.GetExport(library, "rokat_video_encoder_packet");
            _encoderDestroy = (delegate* unmanaged[Cdecl]<nint, void>)
                NativeLibrary.GetExport(library, "rokat_video_encoder_destroy");
            _decoderCreate = (delegate* unmanaged[Cdecl]<int, int, int, int, nint>)
                NativeLibrary.GetExport(library, "rokat_video_decoder_create");
            _decoderSubmit = (delegate* unmanaged[Cdecl]<nint, byte*, int, int>)
                NativeLibrary.GetExport(library, "rokat_video_decoder_submit");
            _decoderRead = (delegate* unmanaged[Cdecl]<nint, DecodedPicture*, int>)
                NativeLibrary.GetExport(library, "rokat_video_decoder_read");
            _decoderCopyFrame = (delegate* unmanaged[Cdecl]<nint, byte*, int, int, int>)
                NativeLibrary.GetExport(library, "rokat_video_decoder_copy_frame");
            _decoderDestroy = (delegate* unmanaged[Cdecl]<nint, void>)
                NativeLibrary.GetExport(library, "rokat_video_decoder_destroy");
        }
        catch
        {
            NativeLibrary.Free(library);
            throw;
        }
    }

    public ScreenEncoderCapabilities ProbeScreenEncoders()
    {
        var av1 = _encoderHasHardware((int)MediaVideoCodec.Av1) != 0;
        // Use the same dimensions as the native capability probe. Open H.264 once
        // so we can identify AMF without a second hardware probe or a new ABI.
        var context = _encoderCreate(640, 360, 0, 640, 360, 30, 30, 1000, 0, 0, (int)MediaVideoCodec.H264);
        if (context == 0) return new ScreenEncoderCapabilities(av1, false);
        try
        {
            var backend = GetEncoderImplementation(context);
            return new ScreenEncoderCapabilities(av1, backend is "h264_nvenc" or "h264_amf" or "h264_mf")
            {
                H264Amf = backend == "h264_amf"
            };
        }
        finally
        {
            _encoderDestroy(context);
        }
    }

    public nint CreateEncoder(VideoFrame input, (int Width, int Height) output, int fps, int profileFps, int bitrate,
        bool scalable, bool useCpuScreenProcessing, MediaVideoCodec codec)
    {
        var context = _encoderCreate(input.Width, input.Height, input.Format == VideoPixelFormat.Bgra32 ? 0 : 1,
            output.Width, output.Height, fps, profileFps, bitrate, scalable ? 1 : 0, useCpuScreenProcessing ? 1 : 0,
            (int)codec);
        return context != 0 ? context : throw new IOException($"Could not open the native {codec} encoder.");
    }

    public int Encode(nint context, VideoFrame frame, bool forceKeyframe, bool repeated, int keyframeSizeLimit,
        out bool usedKeyframeHeadroom)
    {
        var storage = frame.PixelsWithPadding;
        int usedHeadroom;
        int packetCount;
        fixed (byte* pixels = storage.Span)
            packetCount = _encoderEncode(context, pixels, storage.Length, frame.Stride, forceKeyframe ? 1 : 0,
                repeated ? 1 : 0, frame.Timestamp.Ticks / TimeSpan.TicksPerMillisecond, keyframeSizeLimit, &usedHeadroom);
        usedKeyframeHeadroom = usedHeadroom != 0;
        return packetCount;
    }

    public (string Reason, int NativeStatus, string Backend) GetEncodeFailure(nint context, int packetCount,
        int expectedPacketCount)
    {
        if (packetCount > 0 && packetCount != expectedPacketCount)
            return ("unexpectedLayerCount", packetCount, EncoderName(_encoderBackend(context)));

        var nativeStatus = 0;
        var backend = 0;
        var error = _encoderLastError(context, &nativeStatus, &backend);
        return (EncodeFailureReason(error), nativeStatus, EncoderName(backend));
    }

    public (string Reason, int NativeStatus, string Backend)? TakeEncoderRecovery(nint context)
    {
        var nativeStatus = 0;
        var backend = 0;
        var error = _encoderTakeRecovery(context, &nativeStatus, &backend);
        return error == 0 ? null : (EncodeFailureReason(error), nativeStatus, EncoderName(backend));
    }

    private static string EncodeFailureReason(int error) => error switch
    {
        1 => "invalidCapture",
        2 => "conversionFailed",
        3 => "backendUnavailable",
        4 => "encodeSendFrameFailed",
        5 => "encodePacketUnavailable",
        6 => "encodePacketInvalid",
        7 => "forcedKeyframeMissing",
        _ => "backendUnavailable"
    };

    private static string EncoderName(int backend) => backend switch
    {
        0 => "av1_nvenc",
        1 => "av1_amf",
        2 => "libaom-av1",
        3 => "h264_nvenc",
        4 => "h264_amf",
        5 => "h264_mf",
        6 => "av1_mf",
        7 => "libopenh264",
        _ => "unknown"
    };

    public string GetEncoderImplementation(nint context) => EncoderName(_encoderBackend(context));

    /// <summary>Applies a rate update and reports whether callers must force the next keyframe.</summary>
    public PionVideoRateUpdate ResetRate(nint context, int fps, int bitrate) =>
        _encoderResetRate(context, fps, bitrate) switch
        {
            1 => PionVideoRateUpdate.Applied,
            2 => PionVideoRateUpdate.KeyframeRequired,
            _ => PionVideoRateUpdate.Failed
        };

    /// <summary>Returns the last AV1 qindex (0–255) or H.264 quantizer, or -1 if unavailable.</summary>
    public int GetLastQuantizer(nint context) => _encoderLastQuantizer(context);

    public PionScalableFrame ReadPacket(nint context, byte spatial, bool screen)
    {
        int length, temporal, flags;
        var packet = _encoderPacket(context, spatial, &length, &temporal, &flags);
        var maxPacketSize = screen ? MaxScreenPacketSize : MaxCameraPacketSize;
        if (packet == null || length < 1 || length > maxPacketSize || temporal is < 0 or > 2 || (flags & ~3) != 0)
            throw new InvalidDataException("The native video encoder returned an invalid packet.");
        return new PionScalableFrame(spatial, (byte)temporal, (byte)flags, (nint)packet, length);
    }

    public void DestroyEncoder(nint context) => _encoderDestroy(context);

    public nint CreateDecoder(MediaVideoFormat format, int maxPixels)
    {
        var context = _decoderCreate(format.Width, format.Height, maxPixels, (int)format.Codec);
        return context != 0 ? context : throw new IOException($"Could not open the native {format.Codec} decoder.");
    }

    public bool TrySubmit(nint context, ReadOnlySpan<byte> packet)
    {
        fixed (byte* input = packet)
            return _decoderSubmit(context, input, packet.Length) switch
            {
                0 => true,
                DecodeInvalidData => false,
                _ => throw new IOException("The native video decoder could not accept the packet.")
            };
    }

    public VideoFrame? ReadFrame(nint context, VideoFrameMemoryPool pool, out (int Width, int Height) sourceSize,
        out bool invalidData)
    {
        DecodedPicture picture;
        var status = _decoderRead(context, &picture);
        sourceSize = default;
        invalidData = status == DecodeInvalidData;
        if (invalidData || status == 0) return null;
        if (status < 0 || picture.Width is < 1 or > 7680 ||
            picture.Height is < 1 or > 4320)
            throw new IOException("The native video decoder could not produce a frame.");

        sourceSize = (picture.SourceWidth, picture.SourceHeight);
        var stride = picture.Width * 4;
        var length = checked(stride * picture.Height);
        var pixels = pool.Rent(length);
        try
        {
            var storage = pixels.Memory;
            fixed (byte* output = storage.Span)
                if (_decoderCopyFrame(context, output, storage.Length, stride) < 0)
                    throw new IOException("The native video decoder could not convert the frame.");
            return new VideoFrame(pixels, length, picture.Width, picture.Height, stride, VideoPixelFormat.Bgra32,
                System.Diagnostics.Stopwatch.GetElapsedTime(0));
        }
        catch
        {
            pixels.Dispose();
            throw;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DecodedPicture
    {
        public int Width, Height, SourceWidth, SourceHeight;
    }

    public void DestroyDecoder(nint context) => _decoderDestroy(context);
}

/// <summary>Result of applying a new encoder rate through the native backend.</summary>
internal enum PionVideoRateUpdate
{
    Failed,
    Applied,
    KeyframeRequired
}
