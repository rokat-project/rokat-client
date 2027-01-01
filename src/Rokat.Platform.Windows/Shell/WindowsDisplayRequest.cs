using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Power;
using Windows.Win32.System.Threading;

namespace Rokat.Platform.Windows.Shell;

/// <summary>Keeps the display on until the Windows power request is disposed.</summary>
public sealed class WindowsDisplayRequest : IDisposable
{
    private readonly SafeFileHandle _handle;

    private WindowsDisplayRequest(SafeFileHandle handle)
    {
        _handle = handle;
    }

    public static bool IsResumeMessage(uint message, nint parameter)
    {
        return message == PInvoke.WM_POWERBROADCAST && parameter == PInvoke.PBT_APMRESUMEAUTOMATIC;
    }

    public static unsafe WindowsDisplayRequest Acquire(string reason)
    {
        fixed (char* text = reason)
        {
            var context = new REASON_CONTEXT
            {
                Version = PInvoke.POWER_REQUEST_CONTEXT_VERSION,
                Flags = POWER_REQUEST_CONTEXT_FLAGS.POWER_REQUEST_CONTEXT_SIMPLE_STRING,
                Reason = new REASON_CONTEXT._Reason_e__Union { SimpleReasonString = new PWSTR(text) }
            };
            var handle = new SafeFileHandle((nint)PInvoke.PowerCreateRequest(&context).Value, ownsHandle: true);
            if (!handle.IsInvalid &&
                PInvoke.PowerSetRequest(handle, POWER_REQUEST_TYPE.PowerRequestDisplayRequired) &&
                PInvoke.PowerSetRequest(handle, POWER_REQUEST_TYPE.PowerRequestSystemRequired))
            {
                return new WindowsDisplayRequest(handle);
            }

            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new Win32Exception(error);
        }
    }

    public void Dispose()
    {
        if (_handle.IsClosed) return;
        PInvoke.PowerClearRequest(_handle, POWER_REQUEST_TYPE.PowerRequestDisplayRequired);
        PInvoke.PowerClearRequest(_handle, POWER_REQUEST_TYPE.PowerRequestSystemRequired);
        _handle.Dispose();
    }
}
