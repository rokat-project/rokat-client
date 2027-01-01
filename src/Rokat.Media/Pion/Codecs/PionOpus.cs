using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Rokat.Media.Frames;

namespace Rokat.Media.Pion.Codecs;

/// <summary>Uses libopus to encode and decode the 48 kHz PCM used by Rokat's media coordinators.</summary>
internal sealed unsafe class PionOpus
{
    public const int SampleRate = 48_000;
    public const int PacketSamples = 960;
    public const int MaximumPacketBytes = 1275;
    private const int SetInbandFec = 4012;
    private const int SetPacketLossPercent = 4014;
    private const int ResetState = 4028;

    private static readonly ConcurrentDictionary<string, Lazy<PionOpus>> Libraries =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly nint _library;
    private readonly delegate* unmanaged[Cdecl]<int, int, int, int*, nint> _encoderCreate;
    private readonly delegate* unmanaged[Cdecl]<nint, int, int, int> _encoderControl;
    private readonly delegate* unmanaged[Cdecl]<nint, int, int> _encoderReset;
    private readonly delegate* unmanaged[Cdecl]<nint, float*, int, byte*, int, int> _encode;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _encoderDestroy;
    private readonly delegate* unmanaged[Cdecl]<int, int, int*, nint> _decoderCreate;
    private readonly delegate* unmanaged[Cdecl]<nint, int, int> _decoderControl;
    private readonly delegate* unmanaged[Cdecl]<nint, byte*, int, float*, int, int, int> _decode;
    private readonly delegate* unmanaged[Cdecl]<nint, void> _decoderDestroy;

    public static PionOpus Load(string path) => Libraries.GetOrAdd(path,
        static file => new Lazy<PionOpus>(() => new PionOpus(file))).Value;

    private PionOpus(string path)
    {
        _library = NativeLibrary.Load(path);
        try
        {
            _encoderCreate = (delegate* unmanaged[Cdecl]<int, int, int, int*, nint>)Export("opus_encoder_create");
            var encoderControl = Export("opus_encoder_ctl");
            _encoderControl = (delegate* unmanaged[Cdecl]<nint, int, int, int>)encoderControl;
            _encoderReset = (delegate* unmanaged[Cdecl]<nint, int, int>)encoderControl;
            _encode = (delegate* unmanaged[Cdecl]<nint, float*, int, byte*, int, int>)Export("opus_encode_float");
            _encoderDestroy = (delegate* unmanaged[Cdecl]<nint, void>)Export("opus_encoder_destroy");
            _decoderCreate = (delegate* unmanaged[Cdecl]<int, int, int*, nint>)Export("opus_decoder_create");
            _decoderControl = (delegate* unmanaged[Cdecl]<nint, int, int>)Export("opus_decoder_ctl");
            _decode = (delegate* unmanaged[Cdecl]<nint, byte*, int, float*, int, int, int>)Export("opus_decode_float");
            _decoderDestroy = (delegate* unmanaged[Cdecl]<nint, void>)Export("opus_decoder_destroy");
        }
        catch
        {
            NativeLibrary.Free(_library);
            throw;
        }
    }

    public nint CreateEncoder(int channels, int? bitrateKbps)
    {
        const int voip = 2048;
        const int audio = 2049;
        const int setBitrate = 4002;
        int error;
        var encoder = _encoderCreate(SampleRate, channels, channels == 1 ? voip : audio, &error);
        if (encoder == 0) throw new InvalidOperationException($"Opus encoder creation failed ({error}).");
        if (bitrateKbps is not null && _encoderControl(encoder, setBitrate, bitrateKbps.Value * 1000) != 0)
            return DestroyAndThrow(encoder, "Opus bitrate configuration failed.");
        if (channels == 1 && (_encoderControl(encoder, SetInbandFec, 1) != 0 ||
                              _encoderControl(encoder, SetPacketLossPercent, 5) != 0))
            return DestroyAndThrow(encoder, "Opus voice FEC configuration failed.");
        return encoder;
    }

    public nint CreateDecoder(int channels)
    {
        int error;
        var decoder = _decoderCreate(SampleRate, channels, &error);
        return decoder != 0 ? decoder : throw new InvalidOperationException($"Opus decoder creation failed ({error}).");
    }

    public int Encode(nint encoder, ReadOnlySpan<float> samples, byte[] encoded)
    {
        fixed (float* input = samples)
        fixed (byte* output = encoded)
        {
            var length = _encode(encoder, input, PacketSamples, output, encoded.Length);
            return length > 0 ? length : throw new InvalidOperationException($"Opus encoding failed ({length}).");
        }
    }

    public AudioFrame? Decode(nint decoder, ReadOnlySpan<byte> packet, int channels, TimeSpan timestamp,
        bool fec = false, bool concealLoss = false)
    {
        if ((!concealLoss && packet.IsEmpty) || packet.Length > MaximumPacketBytes) return null;
        var samples = MemoryPool<float>.Shared.Rent(PacketSamples * channels);
        int decoded;
        fixed (byte* input = packet)
        fixed (float* output = samples.Memory.Span)
            decoded = _decode(decoder, input, packet.Length, output, PacketSamples, fec ? 1 : 0);
        if (decoded > 0) return new AudioFrame(samples, decoded * channels, SampleRate, channels, timestamp);
        samples.Dispose();
        return null;
    }

    public void ResetEncoder(nint encoder)
    {
        if (_encoderReset(encoder, ResetState) != 0)
            throw new InvalidOperationException("Opus encoder reset failed.");
    }

    public void ResetDecoder(nint decoder)
    {
        if (_decoderControl(decoder, ResetState) != 0)
            throw new InvalidOperationException("Opus decoder reset failed.");
    }

    public void DestroyEncoder(nint state) => _encoderDestroy(state);
    public void DestroyDecoder(nint state) => _decoderDestroy(state);

    private nint DestroyAndThrow(nint encoder, string message)
    {
        _encoderDestroy(encoder);
        throw new InvalidOperationException(message);
    }

    private nint Export(string name) => NativeLibrary.GetExport(_library, name);
}
