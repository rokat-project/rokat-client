using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Foundation.Metadata;
using Windows.Graphics.Capture;
using Windows.Security.Authorization.AppCapabilityAccess;
using WinRT;

namespace Rokat.Platform.Windows.Video;

/// <summary>Requests borderless WGC capture and applies it without making screen sharing depend on OS permission.</summary>
internal static class WindowsCaptureBorder
{
    private static readonly Guid AccessStatics = new("743ed370-06ec-5040-a58a-901f0f757095");
    private static readonly Guid Session3 = new("f2cdd966-22ae-5ea1-9596-3a289344c3be");

    // These optional APIs were added after our Windows 10 SDK target. Use their
    // WinRT ABI, keeping CsWinRT ownership and the existing minimum OS version.
    // https://learn.microsoft.com/uwp/api/windows.graphics.capture.graphicscaptureaccess.requestaccessasync
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int RequestAccess(nint self, int kind, out nint operation);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetBorderRequired(nint self, byte required);

    internal static async Task RequestAccessAsync(Action<WindowsCaptureBorderDiagnostic>? report,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (!ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession",
                    "IsBorderRequired"))
            {
                report?.Invoke(new WindowsCaptureBorderDiagnostic("RequestAccess", "ApiUnavailable"));
                return;
            }

            using var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureAccess", AccessStatics);
            var request = Marshal.GetDelegateForFunctionPointer<RequestAccess>(
                Marshal.ReadIntPtr(Marshal.ReadIntPtr(factory.ThisPtr), 6 * nint.Size));
            // GraphicsCaptureAccessKind.Borderless = 0. Windows decides whether
            // access is granted; denied access must leave ordinary capture usable.
            ThrowIfFailed(request(factory.ThisPtr, 0, out var pointer));
            try
            {
                var operation = MarshalInterface<IAsyncOperation<AppCapabilityAccessStatus>>.FromAbi(pointer);
                var status = await operation.AsTask(cancellationToken).ConfigureAwait(false);
                report?.Invoke(new WindowsCaptureBorderDiagnostic("RequestAccess",
                    status == AppCapabilityAccessStatus.Allowed ? "Allowed" : "NotAllowed", status.ToString()));
            }
            finally
            {
                Marshal.Release(pointer);
            }
        }
        catch (Exception error) when (IsOptionalApiFailure(error))
        {
            report?.Invoke(new WindowsCaptureBorderDiagnostic("RequestAccess", "Failed",
                ErrorType: error.GetType().Name, HResult: error.HResult));
        }
    }

    internal static void TryDisable(GraphicsCaptureSession session, string stage,
        Action<WindowsCaptureBorderDiagnostic>? report)
    {
        try
        {
            if (!ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession",
                    "IsBorderRequired"))
                return;
            var iid = Session3;
            ThrowIfFailed(Marshal.QueryInterface(((IWinRTObject)session).NativeObject.ThisPtr, in iid,
                out var pointer));
            try
            {
                // IInspectable occupies slots 0–5, followed by the getter and setter.
                var setBorderRequired = Marshal.GetDelegateForFunctionPointer<SetBorderRequired>(
                    Marshal.ReadIntPtr(Marshal.ReadIntPtr(pointer), 7 * nint.Size));
                ThrowIfFailed(setBorderRequired(pointer, 0));
            }
            finally
            {
                Marshal.Release(pointer);
            }

            // Success means Windows accepted the preference, not that the border is
            // invisible: user/system policy and other capture sessions can require it.
            report?.Invoke(new WindowsCaptureBorderDiagnostic(stage, "PreferenceApplied"));
        }
        catch (Exception error) when (IsOptionalApiFailure(error))
        {
            // A system policy can change after consent. Keep the Windows border
            // in that case instead of preventing the stream from starting.
            report?.Invoke(new WindowsCaptureBorderDiagnostic(stage, "Failed", ErrorType: error.GetType().Name,
                HResult: error.HResult));
        }
    }

    private static void ThrowIfFailed(int hresult)
    {
        // Keep all native HRESULT failures on the optional-API path: CLR mapping
        // would turn some of them into InvalidCastException or ArgumentException.
        if (hresult < 0) throw new COMException("Windows capture border API failed.", hresult);
    }

    private static bool IsOptionalApiFailure(Exception error)
    {
        return error is COMException or UnauthorizedAccessException or NotSupportedException
            or InvalidCastException or NotImplementedException;
    }
}
