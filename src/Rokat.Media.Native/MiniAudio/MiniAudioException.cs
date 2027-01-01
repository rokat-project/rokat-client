namespace Rokat.Media.Native.MiniAudio;

/// <summary>Reports a failed native MiniAudio operation with its MiniAudio result code.</summary>
public sealed class MiniAudioException(string operation, int resultCode)
    : Exception($"Could not {operation}: {NativeResultDescription(resultCode)} (MiniAudio {resultCode}).")
{
    internal static void ThrowIfFailed(int result, string operation)
    {
        if (result != 0) throw new MiniAudioException(operation, result);
    }

    private static unsafe string NativeResultDescription(int resultCode)
    {
        const string fallback = "native operation failed";
        try
        {
            Span<byte> buffer = stackalloc byte[256];
            fixed (byte* pointer = buffer)
            {
                if (MiniAudioContext.NativeResultDescription(resultCode, pointer, (uint)buffer.Length) != 0)
                    return fallback;
            }

            return MiniAudioContext.DecodeNullTerminated(buffer);
        }
        catch
        {
            return fallback;
        }
    }
}
