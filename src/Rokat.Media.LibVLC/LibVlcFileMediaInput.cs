using LibVLCSharp.Shared;

namespace Rokat.Media.LibVLC;

/// <summary>Stops native reads after a source failure while retaining the failure for the player's state.</summary>
internal sealed class LibVlcFileMediaInput(Stream source) : MediaInput
{
    private int _failed;
    private Exception? _failure;

    public bool HasFailed => Volatile.Read(ref _failed) != 0;
    public Exception? Failure => Volatile.Read(ref _failure);

    public override bool Open(out ulong size)
    {
        size = ulong.MaxValue;
        if (HasFailed) return false;
        try
        {
            CanSeek = source.CanSeek;
            if (!CanSeek) return true;
            size = checked((ulong)source.Length);
            source.Seek(0, SeekOrigin.Begin);
            return true;
        }
        catch (Exception exception)
        {
            Volatile.Write(ref _failure, exception);
            Volatile.Write(ref _failed, 1);
            return false;
        }
    }

    public override unsafe int Read(IntPtr buf, uint len)
    {
        if (HasFailed) return 0;
        try
        {
            return source.Read(new Span<byte>(buf.ToPointer(), (int)Math.Min(len, int.MaxValue)));
        }
        catch (Exception exception)
        {
            // LibVLC may retry -1 indefinitely at the same offset. EOF terminates
            // decoder reads; HasFailed keeps this distinct from successful completion.
            Volatile.Write(ref _failure, exception);
            Volatile.Write(ref _failed, 1);
            return 0;
        }
    }

    public override bool Seek(ulong offset)
    {
        if (HasFailed || offset > long.MaxValue) return false;
        try
        {
            source.Seek((long)offset, SeekOrigin.Begin);
            return true;
        }
        catch (Exception exception)
        {
            Volatile.Write(ref _failure, exception);
            Volatile.Write(ref _failed, 1);
            return false;
        }
    }

    public override void Close()
    {
        // The player owns the source and cancels/disposes it before native teardown.
    }
}
