using System.Text.Json;
using Rokat.Contracts.Media;
using Rokat.Media.Frames;
using Rokat.Media.Pion.Transport;
using Rokat.Media.Video;

namespace Rokat.Media.Pion.Connection;

/// <summary>Matches the catalog's single outstanding image request without consuming signaling acknowledgements.</summary>
internal sealed class PionScreenPreviewReceiver
{
    private const int MaximumBase64Length = (ScreenPreviewCodec.MaximumBytes + 2) / 3 * 4;
    private Pending? _pending;

    public void ReceivePart(byte[] message)
    {
        var pending = Volatile.Read(ref _pending);
        if (pending is null || pending.Fragments.Accept(message) is not { } frame) return;
        try
        {
            if (JsonSerializer.Deserialize(frame, PionJsonContext.Default.PionNotification) is
                { Type: "screen-preview-frame" } notice)
                Receive(notice);
        }
        catch (JsonException) { }
    }

    public async Task<VideoFrame?> ReadAsync(PionScreenPreviewRequest request,
        Func<PionScreenPreviewRequest, CancellationToken, Task> send, CancellationToken ct)
    {
        var pending = new Pending(request.Slot, request.Epoch);
        if (Interlocked.CompareExchange(ref _pending, pending, null) is not null) return null;
        try
        {
            ct.ThrowIfCancellationRequested();
            await send(request, ct).ConfigureAwait(false);
            var encoded = await pending.Reply.Task.WaitAsync(ct).ConfigureAwait(false);
            if (encoded is null) return null;

            // Decode on the requesting worker. The bridge reader also services voice and video.
            ct.ThrowIfCancellationRequested();
            return ScreenPreviewCodec.Decode(Convert.FromBase64String(encoded));
        }
        catch (FormatException) { return null; }
        finally
        {
            Interlocked.CompareExchange(ref _pending, null, pending);
        }
    }

    public void Receive(PionNotification notice)
    {
        var pending = Volatile.Read(ref _pending);
        if (pending is null || notice.Slot != pending.Slot || notice.Epoch != pending.Epoch) return;
        pending.Reply.TrySetResult(notice.Image is { Length: > 0 and <= MaximumBase64Length } image ? image : null);
    }

    private sealed record Pending(int Slot, long Epoch)
    {
        internal ScreenPreviewFragments Fragments { get; } = new();
        internal TaskCompletionSource<string?> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
