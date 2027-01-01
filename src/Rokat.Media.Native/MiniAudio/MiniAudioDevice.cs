using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rokat.Media.Native.MiniAudio;

/// <summary>Owns a running or stopped MiniAudio capture or playback device and its managed callback root.</summary>
public sealed unsafe class MiniAudioDevice : IDisposable
{
    private readonly Lock _sync = new();
    private readonly MiniAudioContext _owner;
    private readonly CallbackState _callbackState;
    private GCHandle _callbackRoot;
    private nint _handle;

    internal MiniAudioDevice(
        MiniAudioContext owner,
        bool capture,
        int sampleRate,
        int channels,
        int periodMs,
        int periods,
        string? deviceId,
        MiniAudioCaptureCallback? captureCallback,
        MiniAudioPlaybackCallback? playbackCallback)
    {
        _owner = owner;
        _callbackState = new CallbackState(captureCallback, playbackCallback, channels);
        _callbackRoot = GCHandle.Alloc(_callbackState);
        try
        {
            var result = MiniAudioContext.DeviceNativeMethods.DeviceOpen(owner.Handle, capture ? 1 : 0,
                (uint)sampleRate, (uint)channels, (uint)periodMs, (uint)periods, deviceId,
                &OnAudio, GCHandle.ToIntPtr(_callbackRoot), out _handle);
            MiniAudioException.ThrowIfFailed(result, "open MiniAudio device");
        }
        catch
        {
            _callbackRoot.Free();
            _callbackRoot = default;
            throw;
        }
    }

    /// <summary>Returns whether MiniAudio currently considers the device started.</summary>
    public bool IsStarted
    {
        get
        {
            lock (_sync)
            {
                return _handle != 0 && Volatile.Read(ref _callbackState.AudioEnabled) != 0 &&
                       MiniAudioContext.DeviceNativeMethods.DeviceIsStarted(_handle) != 0;
            }
        }
    }

    /// <summary>Starts device callbacks from a control thread.</summary>
    public void Start()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            Volatile.Write(ref _callbackState.AudioEnabled, 1);
            try
            {
                MiniAudioException.ThrowIfFailed(MiniAudioContext.DeviceNativeMethods.DeviceStart(_handle),
                    "start MiniAudio device");
            }
            catch
            {
                Volatile.Write(ref _callbackState.AudioEnabled, 0);
                throw;
            }
        }
    }

    /// <summary>Stops callbacks and waits for the native stop operation from a control thread.</summary>
    public void Stop()
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            // The WASAPI backend can restart an endpoint when it becomes available again.
            Volatile.Write(ref _callbackState.AudioEnabled, 0);
            MiniAudioException.ThrowIfFailed(MiniAudioContext.DeviceNativeMethods.DeviceStop(_handle),
                "stop MiniAudio device");
        }
    }

    /// <summary>Uninitializes the device from a control thread before releasing the callback root.</summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_handle == 0) return;
            var handle = _handle;
            _handle = 0;
            Volatile.Write(ref _callbackState.AudioEnabled, 0);
            try
            {
                MiniAudioContext.DeviceNativeMethods.DeviceClose(handle);
            }
            finally
            {
                if (_callbackRoot.IsAllocated) _callbackRoot.Free();
                _owner.OnDeviceDisposed(this);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnAudio(nint userData, float* input, float* output, uint frameCount)
    {
        var callbackState = (CallbackState?)GCHandle.FromIntPtr(userData).Target;
        if (callbackState is null || Volatile.Read(ref callbackState.AudioEnabled) == 0 ||
            frameCount > int.MaxValue / callbackState.Channels) return;
        var samplesCount = checked((int)frameCount);
        try
        {
            if (callbackState.Capture is { } capture && input != null)
                capture(new ReadOnlySpan<float>(input, samplesCount * callbackState.Channels));
            else if (callbackState.Playback is { } playback && output != null)
            {
                // The native callback supplies silence before each mix.
                playback(new Span<float>(output, samplesCount * callbackState.Channels));
            }
        }
        catch
        {
            if (output != null)
                new Span<float>(output, samplesCount * callbackState.Channels).Clear();
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_handle == 0, this);
    }

    private sealed class CallbackState(
        MiniAudioCaptureCallback? capture,
        MiniAudioPlaybackCallback? playback,
        int channels)
    {
        public MiniAudioCaptureCallback? Capture { get; } = capture;
        public MiniAudioPlaybackCallback? Playback { get; } = playback;
        public int Channels { get; } = channels;
        public int AudioEnabled;
    }
}
