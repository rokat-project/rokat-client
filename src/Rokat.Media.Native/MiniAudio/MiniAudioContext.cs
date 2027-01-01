using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text;

namespace Rokat.Media.Native.MiniAudio;

/// <summary>Consumes one transient capture buffer on MiniAudio's audio thread.</summary>
/// <remarks>Copy data needed later and never call device lifecycle methods from this callback.</remarks>
public delegate void MiniAudioCaptureCallback(ReadOnlySpan<float> samples);

/// <summary>Fills one playback buffer on MiniAudio's audio thread.</summary>
/// <remarks>Never call device lifecycle methods from this callback.</remarks>
public delegate void MiniAudioPlaybackCallback(Span<float> samples);

public sealed record MiniAudioDeviceInfo(string Name, string Id, string Backend, bool IsDefault);

/// <summary>Owns a MiniAudio context, enumerates devices, and creates audio devices and decoders.</summary>
public sealed unsafe partial class MiniAudioContext : IDisposable
{
    private const int NameBufferSize = 1024;
    private const int IdBufferSize = 2048;
    private readonly Lock _sync = new();
    private readonly HashSet<MiniAudioDevice> _devices = [];
    private nint _handle;

    public MiniAudioContext()
    {
        MiniAudioException.ThrowIfFailed(NativeMethods.ContextCreate(out _handle), "initialize MiniAudio context");
        try
        {
            Backend = ReadBackend(_handle);
        }
        catch
        {
            NativeMethods.ContextDestroy(_handle);
            _handle = 0;
            throw;
        }
    }

    private string Backend { get; }

    /// <summary>Returns persistent backend-qualified device IDs for the requested direction.</summary>
    public IReadOnlyList<MiniAudioDeviceInfo> EnumerateDevices(bool capture)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            MiniAudioException.ThrowIfFailed(NativeMethods.ContextGetDeviceCount(_handle, capture ? 1 : 0, out var count),
                "enumerate MiniAudio devices");
            var result = new MiniAudioDeviceInfo[count];
            Span<byte> name = stackalloc byte[NameBufferSize];
            Span<byte> id = stackalloc byte[IdBufferSize];
            for (uint i = 0; i < count; i++)
            {
                fixed (byte* namePointer = name)
                fixed (byte* idPointer = id)
                {
                    MiniAudioException.ThrowIfFailed(
                        NativeMethods.ContextGetDeviceInfo(_handle, capture ? 1 : 0, i,
                            namePointer, (uint)name.Length, idPointer, (uint)id.Length, out var isDefault),
                        "read MiniAudio device information");
                    result[i] = new MiniAudioDeviceInfo(DecodeNullTerminated(name), DecodeNullTerminated(id), Backend,
                        isDefault != 0);
                }
            }

            return result;
        }
    }

    /// <summary>Opens a float32 stream; a null ID selects the MiniAudio default.</summary>
    /// <remarks>Data callbacks run on the MiniAudio worker. Do not start, stop or dispose devices from a callback.</remarks>
    public MiniAudioDevice OpenDevice(
        bool capture,
        int sampleRate,
        int channels,
        int periodMs,
        int periods,
        string? deviceId,
        MiniAudioCaptureCallback? captureCallback,
        MiniAudioPlaybackCallback? playbackCallback)
    {
        if (sampleRate is < 8_000 or > 192_000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        if (channels is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(channels));
        if (periodMs is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(periodMs));
        if (periods is < 1 or > 16) throw new ArgumentOutOfRangeException(nameof(periods));
        if (capture ? captureCallback is null || playbackCallback is not null : playbackCallback is null || captureCallback is not null)
            throw new ArgumentException("Provide exactly one callback matching the stream direction.");

        lock (_sync)
        {
            ThrowIfDisposed();
            var device = new MiniAudioDevice(this, capture, sampleRate, channels, periodMs, periods, deviceId,
                captureCallback, playbackCallback);
            _devices.Add(device);
            return device;
        }
    }

    /// <summary>Decodes an in-memory WAV to interleaved float samples at the requested output format.</summary>
    public float[] DecodeWav(ReadOnlySpan<byte> wav, int outputSampleRate, int outputChannels)
    {
        if (wav.IsEmpty) throw new ArgumentException("WAV data cannot be empty.", nameof(wav));
        if (wav.Length > 32 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(wav), "WAV data is limited to 32 MiB.");
        if (outputSampleRate is < 8_000 or > 192_000) throw new ArgumentOutOfRangeException(nameof(outputSampleRate));
        if (outputChannels is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(outputChannels));

        lock (_sync)
        {
            ThrowIfDisposed();
            fixed (byte* wavPointer = wav)
            {
                MiniAudioException.ThrowIfFailed(
                    NativeMethods.DecodeWav(wavPointer, (nuint)wav.Length, (uint)outputSampleRate,
                        (uint)outputChannels, out var nativeSamples, out var frameCount),
                    "decode WAV with MiniAudio");
                try
                {
                    if (frameCount > int.MaxValue / (uint)outputChannels)
                        throw new MiniAudioException("decoded WAV is too large", -1);
                    var samples = new float[(int)(frameCount * (uint)outputChannels)];
                    Marshal.Copy(nativeSamples, samples, 0, samples.Length);
                    return samples;
                }
                finally
                {
                    NativeMethods.Free(nativeSamples);
                }
            }
        }
    }

    public void Dispose()
    {
        MiniAudioDevice[] devices;
        nint handle;
        lock (_sync)
        {
            handle = _handle;
            if (handle == 0) return;
            _handle = 0;
            devices = [.. _devices];
        }

        foreach (var device in devices) device.Dispose();
        NativeMethods.ContextDestroy(handle);
    }

    internal void OnDeviceDisposed(MiniAudioDevice device)
    {
        lock (_sync) _devices.Remove(device);
    }

    internal static string DecodeNullTerminated(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? bytes : bytes[..end]);
    }

    private static string ReadBackend(nint context)
    {
        Span<byte> buffer = stackalloc byte[64];
        fixed (byte* pointer = buffer)
        {
            MiniAudioException.ThrowIfFailed(NativeMethods.ContextGetBackend(context, pointer, (uint)buffer.Length),
                "read MiniAudio backend");
        }

        return DecodeNullTerminated(buffer);
    }

    internal static int NativeResultDescription(int result, byte* output, uint capacity) =>
        NativeMethods.ResultDescription(result, output, capacity);

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
    }

    internal nint Handle => _handle;

    private static partial class NativeMethods
    {
        private const string Library = "RokatMiniAudio.dll";

        [LibraryImport(Library, EntryPoint = "rm_context_create")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial int ContextCreate(out nint context);
        [LibraryImport(Library, EntryPoint = "rm_context_destroy")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial void ContextDestroy(nint context);
        [LibraryImport(Library, EntryPoint = "rm_context_get_backend")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial int ContextGetBackend(nint context, byte* output, uint capacity);
        [LibraryImport(Library, EntryPoint = "rm_context_get_device_count")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial int ContextGetDeviceCount(nint context, int capture, out uint count);
        [LibraryImport(Library, EntryPoint = "rm_context_get_device_info")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial int ContextGetDeviceInfo(nint context, int capture, uint index,
            byte* name, uint nameCapacity, byte* id, uint idCapacity, out int isDefault);
        [LibraryImport(Library, EntryPoint = "rm_result_description")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial int ResultDescription(int result, byte* output, uint capacity);
        [LibraryImport(Library, EntryPoint = "rm_decode_wav")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial int DecodeWav(void* bytes, nuint byteCount, uint sampleRate, uint channels,
            out nint samples, out ulong frameCount);
        [LibraryImport(Library, EntryPoint = "rm_free")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial void Free(nint memory);
    }

    internal static partial class DeviceNativeMethods
    {
        private const string Library = "RokatMiniAudio.dll";

        [LibraryImport(Library, EntryPoint = "rm_device_open", StringMarshalling = StringMarshalling.Utf8)]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial int DeviceOpen(nint context, int capture, uint sampleRate, uint channels,
            uint periodMs, uint periods, [MarshalAs(UnmanagedType.LPUTF8Str)] string? deviceId,
            delegate* unmanaged[Cdecl]<nint, float*, float*, uint, void> callback, nint userData, out nint device);
        [LibraryImport(Library, EntryPoint = "rm_device_start")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial int DeviceStart(nint device);
        [LibraryImport(Library, EntryPoint = "rm_device_is_started")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial int DeviceIsStarted(nint device);
        [LibraryImport(Library, EntryPoint = "rm_device_stop")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial int DeviceStop(nint device);
        [LibraryImport(Library, EntryPoint = "rm_device_close")]
        [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
        internal static partial void DeviceClose(nint device);
    }
}
