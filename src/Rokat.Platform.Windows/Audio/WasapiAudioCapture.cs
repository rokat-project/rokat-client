using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Rokat.Media.Capture;
using Rokat.Media.Frames;

namespace Rokat.Platform.Windows.Audio;

/// <summary>Captures system or process audio through Windows WASAPI loopback.</summary>
public sealed class WasapiSystemAudioCapture(bool conversationOutputIsSeparate = false)
    : ISystemAudioCapture, ISystemAudioCapabilityProvider
{
    internal const string ProcessLoopbackUnsupportedMessage =
        "Process loopback requires Windows 10 version 2004 (build 19041) or later.";

    private static readonly WaveFormat TargetFormat = WaveFormat.CreateIeeeFloatWaveFormat(48_000, 2);
    private readonly WasapiPcmCapture _capture = new(TargetFormat, conversationOutputIsSeparate);

    public SystemAudioCaptureCapability AudioCapability => new(SupportsProcessLoopback, true);

    internal static bool SupportsProcessLoopback => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);

    public Task<IReadOnlyList<CaptureSource>> GetSourcesAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var result = new List<CaptureSource>();
        var capability = AudioCapability;
        if (capability.SupportsProcessLoopback)
            result.Add(new CaptureSource(SystemAudioSourcePolicy.ExcludeApplicationSource,
                "System audio excluding Rokat"));
        if (capability.EndpointLoopbackRequiresSeparateConversationOutput && !conversationOutputIsSeparate)
            return Task.FromResult<IReadOnlyList<CaptureSource>>(result);
        using var enumerator = new MMDeviceEnumerator();
        using var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        for (int index = 0, deviceCount = devices.Count; index < deviceCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var device = devices[index];
            result.Add(new CaptureSource(device.ID, device.FriendlyName));
        }

        return Task.FromResult<IReadOnlyList<CaptureSource>>(result);
    }

    public IAsyncEnumerable<AudioFrame> CaptureAsync(
        string sourceId,
        CancellationToken cancellationToken = default)
    {
        return _capture.CaptureAsync(sourceId, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        return _capture.DisposeAsync();
    }
}

/// <summary>Owns a WASAPI recorder and validates platform capture format and loopback safety.</summary>
internal sealed class WasapiPcmCapture(WaveFormat targetFormat, bool allowEndpointLoopback = false) : IAsyncDisposable
{
    private readonly Lock _sync = new();
    private CancellationTokenSource? _captureCancellation;
    private int _disposed;

    public async IAsyncEnumerable<AudioFrame> CaptureAsync(
        string deviceId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_captureCancellation is not null)
                throw new InvalidOperationException("Only one WASAPI capture can run at a time.");

            _captureCancellation = linkedCancellation;
        }

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var processLoopback = SystemAudioSourcePolicy.TryParse(deviceId,
                checked((uint)Environment.ProcessId), out var processSource);
            using var device = !processLoopback && allowEndpointLoopback ? enumerator.GetDevice(deviceId) : null;
            var builder = new WasapiRecorderBuilder()
                .WithSharedMode()
                .WithEventSync()
                .WithFormat(targetFormat)
                .WithBufferLength(60)
                .WithMmcssThreadPriority("Capture");
            if (processLoopback)
            {
                if (processSource is null)
                    throw new InvalidOperationException("The process audio source is incomplete.");
                if (!WasapiSystemAudioCapture.SupportsProcessLoopback)
                    throw new PlatformNotSupportedException(
                        WasapiSystemAudioCapture.ProcessLoopbackUnsupportedMessage);
                builder = builder.WithProcessLoopback(processSource.ProcessId,
                    processSource.Mode == ProcessAudioCaptureMode.ExcludeProcessTree
                        ? ProcessLoopbackMode.ExcludeTargetProcessTree
                        : ProcessLoopbackMode.IncludeTargetProcessTree);
            }
            else
            {
                if (!allowEndpointLoopback)
                    throw new NotSupportedException(
                        "Endpoint loopback requires conversation output on a separate device. Choose process capture or exclude-rokat.");
                builder = builder.WithDevice(device!).WithLoopbackCapture();
            }

            await using var recorder = await builder.BuildAsync().ConfigureAwait(false);
            var format = recorder.WaveFormat;
            if (format.SampleRate != targetFormat.SampleRate
                || format.Channels != targetFormat.Channels
                || !IsSupportedEncoding(format))
                throw new NotSupportedException(
                    $"WASAPI returned unsupported capture format: {format.SampleRate} Hz, "
                    + $"{format.Channels} channels, {format.Encoding}, {format.BitsPerSample} bits.");

            long capturedFrames = 0;
            await foreach (var buffer in recorder.CaptureAsync(linkedCancellation.Token).ConfigureAwait(false))
            {
                // The virtual process-loopback device can report zero for every packet position.
                // Keep its PCM clock continuous so publication does not fade every block as a gap.
                var position = processLoopback ? capturedFrames : Math.Max(0, buffer.DevicePosition);
                var frame = ConvertBuffer(buffer, format, targetFormat.SampleRate, targetFormat.Channels, position);
                capturedFrames += frame.Samples.Length / frame.Channels;
                yield return frame;
            }
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_captureCancellation, linkedCancellation)) _captureCancellation = null;
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        lock (_sync)
        {
            _captureCancellation?.Cancel();
        }
        return ValueTask.CompletedTask;
    }

    private static AudioFrame ConvertBuffer(
        AudioBuffer buffer,
        WaveFormat format,
        int sampleRate,
        int channels,
        long framePosition)
    {
        var source = buffer.Data.Span;
        var bytesPerSample = format.BitsPerSample / 8;
        var sampleCount = bytesPerSample <= 0 ? 0 : source.Length / bytesPerSample;
        var owner = MemoryPool<float>.Shared.Rent(sampleCount);
        try
        {
            var destination = owner.Memory.Span[..sampleCount];
            if (buffer.Flags.HasFlag(AudioClientBufferFlags.Silent))
                destination.Clear();
            else
                ConvertSamples(source, format, destination);

            var timestamp = TimeSpan.FromSeconds((double)framePosition / sampleRate);
            return new AudioFrame(owner, sampleCount, sampleRate, channels, timestamp);
        }
        catch
        {
            owner.Dispose();
            throw;
        }
    }

    private static void ConvertSamples(ReadOnlySpan<byte> source, WaveFormat format, Span<float> destination)
    {
        if (IsIeeeFloat(format) && format.BitsPerSample == 32)
        {
            var samples = MemoryMarshal.Cast<byte, float>(source);
            for (var index = 0; index < destination.Length; index++)
            {
                var sample = samples[index];
                destination[index] = float.IsFinite(sample) ? Math.Clamp(sample, -1f, 1f) : 0f;
            }

            return;
        }

        if (!IsPcm(format)) throw new NotSupportedException($"Unsupported WASAPI encoding: {format.Encoding}.");

        switch (format.BitsPerSample)
        {
            case 16:
                var int16Samples = MemoryMarshal.Cast<byte, short>(source);
                for (var index = 0; index < destination.Length; index++)
                    destination[index] = int16Samples[index] / 32768f;

                return;
            case 32:
                var int32Samples = MemoryMarshal.Cast<byte, int>(source);
                for (var index = 0; index < destination.Length; index++)
                    destination[index] = int32Samples[index] / 2147483648f;

                return;
            case 24:
                for (var index = 0; index < destination.Length; index++)
                {
                    var offset = index * 3;
                    var sample = source[offset] | (source[offset + 1] << 8) | (source[offset + 2] << 16);
                    if ((sample & 0x0080_0000) != 0) sample |= unchecked((int)0xFF00_0000);

                    destination[index] = sample / 8388608f;
                }

                return;
            case 8:
                for (var index = 0; index < destination.Length; index++)
                    destination[index] = (source[index] - 128) / 128f;

                return;
            default:
                throw new NotSupportedException($"Unsupported PCM bit depth: {format.BitsPerSample}.");
        }
    }

    private static bool IsSupportedEncoding(WaveFormat format)
    {
        return IsIeeeFloat(format) || IsPcm(format);
    }

    private static bool IsIeeeFloat(WaveFormat format)
    {
        return format.Encoding == WaveFormatEncoding.IeeeFloat
               || format is WaveFormatExtensible extensible
               && extensible.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_IEEE_FLOAT;
    }

    private static bool IsPcm(WaveFormat format)
    {
        return format.Encoding == WaveFormatEncoding.Pcm
               || format is WaveFormatExtensible extensible
               && extensible.SubFormat == AudioMediaSubtypes.MEDIASUBTYPE_PCM;
    }
}
