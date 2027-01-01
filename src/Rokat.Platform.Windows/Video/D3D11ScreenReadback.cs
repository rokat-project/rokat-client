using System.Buffers;
using System.Diagnostics;
using Rokat.Media;
using Rokat.Media.Capture;
using Rokat.Media.Frames;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics;

namespace Rokat.Platform.Windows.Video;

/// <summary>Overlaps up to two staging copies with capture and reads only surfaces that the GPU has finished.</summary>
internal sealed class D3D11ScreenReadback(ID3D11Device device, ID3D11DeviceContext context, SizeInt32 size) : IDisposable
{
    private readonly Slot[] _slots = new Slot[2];
    private int _head;
    private int _pending;

    public bool HasPending => _pending > 0;
    public bool IsFull => _pending == _slots.Length;

    public void Queue(ID3D11Texture2D source, WindowsScreenCaptureTiming? timing, long started)
    {
        var index = (_head + _pending) % _slots.Length;
        ref var slot = ref _slots[index];
        var destination = slot.Texture ??= device.CreateTexture2D(new Texture2DDescription
        {
            Width = checked((uint)size.Width),
            Height = checked((uint)size.Height),
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
            BindFlags = BindFlags.None
        });
        context.CopyResource(destination, source);
        // Capture has no Present call to submit this command before the next cadence tick.
        context.Flush();
        if (timing is not null)
        {
            slot.SubmittedAt = Stopwatch.GetTimestamp();
            slot.SubmitTicks = slot.SubmittedAt - started;
        }
        _pending++;
    }

    public VideoFrame? TryRead(TimeSpan timestamp, MemoryPool<byte> pixels, MediaVideoFormat profile,
        WindowsScreenCaptureTiming? timing)
    {
        if (_pending == 0) return null;

        // A completed newer copy makes earlier copies safe to discard on this immediate context.
        if (_pending != _slots.Length) return TryReadSlot(_head, 1, timestamp, pixels, profile, timing);

        var newest = (_head + 1) % _slots.Length;
        return TryReadSlot(newest, 2, timestamp, pixels, profile, timing) ??
               TryReadSlot(_head, 1, timestamp, pixels, profile, timing);
    }

    private VideoFrame? TryReadSlot(int index, int consumed, TimeSpan timestamp, MemoryPool<byte> pixels,
        MediaVideoFormat profile, WindowsScreenCaptureTiming? timing)
    {
        var slot = _slots[index];
        var texture = slot.Texture!;
        var mapStarted = timing is null ? 0 : Stopwatch.GetTimestamp();
        var result = context.Map(texture, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.DoNotWait, out var mapped);
        if (result == Vortice.DXGI.ResultCode.WasStillDrawing)
        {
            timing?.ReadbackBusy();
            return null;
        }
        result.CheckError();

        var mapCompleted = timing is null ? 0 : Stopwatch.GetTimestamp();
        long copyCompleted = 0;
        try
        {
            var source = mapped.AsSpan(checked((int)mapped.RowPitch * size.Height));
            var frame = VideoFrameScaler.CopyWithin(source, size.Width, size.Height, checked((int)mapped.RowPitch),
                VideoPixelFormat.Bgra32, timestamp, profile.Width, profile.Height, pixels);
            if (timing is not null) copyCompleted = Stopwatch.GetTimestamp();
            return frame;
        }
        finally
        {
            context.Unmap(texture, 0);
            _head = (_head + consumed) % _slots.Length;
            _pending -= consumed;
            if (copyCompleted != 0)
                timing!.FreshFrame(slot.SubmitTicks, slot.SubmittedAt, mapStarted, mapCompleted,
                    copyCompleted, Stopwatch.GetTimestamp());
        }
    }

    public void Dispose()
    {
        foreach (var slot in _slots) slot.Texture?.Dispose();
    }

    private struct Slot
    {
        public ID3D11Texture2D? Texture;
        public long SubmittedAt;
        public long SubmitTicks;
    }
}
