using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using Rokat.Media.Audio;
using Rokat.Media.Capture;
using Rokat.Media.Frames;
using Rokat.Platform.Windows.Video;
using Windows.Win32;
using Windows.Win32.System.Diagnostics.ToolHelp;

namespace Rokat.Platform.Windows.Audio;

/// <summary>Offers explicit screen sound sources and validates endpoint routes against actual Windows conversation playback.</summary>
public sealed class WindowsScreenAudioCapture : IScreenAudioCapture
{
    // The low-level endpoint recorder is reachable only after this adapter has validated the route.
    private readonly WasapiSystemAudioCapture _capture = new(true);
    private readonly Lock _sync = new();
    private string? _conversationOutputId;
    private bool _disposed;

    public SystemAudioCaptureCapability AudioCapability => _capture.AudioCapability;

    public Task<IReadOnlyList<CaptureSource>> GetSourcesForScreenAsync(string? screenSourceId,
        string? conversationOutputId,
        CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<CaptureSource>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = new List<CaptureSource>();
            if (AudioCapability.SupportsProcessLoopback)
            {
                var processId = screenSourceId is null
                    ? null
                    : WindowsGraphicsScreenCapture.GetWindowProcessId(screenSourceId);
                if (processId is not null && TryGetSafeProcessName(processId.Value, out var processName))
                    result.Add(new CaptureSource($"process:{processId.Value}", processName));

                result.Add(new CaptureSource(SystemAudioSourcePolicy.ExcludeApplicationSource,
                    "System audio excluding Rokat"));
            }

            using var enumerator = new MMDeviceEnumerator();
            using var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            var output = ResolveConversationOutput(devices, conversationOutputId);
            if (output is null) return result;
            for (int index = 0, deviceCount = devices.Count; index < deviceCount; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var device = devices[index];
                if (!device.ID.Equals(output, StringComparison.OrdinalIgnoreCase))
                    result.Add(new CaptureSource(device.ID, device.FriendlyName));
            }

            return result;
        }, cancellationToken);
    }

    public Task ValidateRouteAsync(string audioSourceId, string? conversationOutputId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(audioSourceId);
        SetConversationOutput(conversationOutputId);
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (SystemAudioSourcePolicy.TryParse(audioSourceId, checked((uint)Environment.ProcessId), out var process))
                ValidateProcessRoute(process);
            else
            {
                using var route = new EndpointRoute(audioSourceId);
                route.Validate(conversationOutputId);
            }
        }, cancellationToken);
    }

    public async IAsyncEnumerable<AudioFrame> CaptureAsync(string sourceId,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var isProcessSource = SystemAudioSourcePolicy.TryParse(sourceId, checked((uint)Environment.ProcessId),
            out var process);
        using var endpointRoute = isProcessSource ? null : new EndpointRoute(sourceId);
        await CheckCurrentRouteAsync(endpointRoute, process, cancellationToken).ConfigureAwait(false);
        var clock = Stopwatch.StartNew();
        var nextValidation = TimeSpan.Zero;
        await foreach (var frame in _capture.CaptureAsync(sourceId, cancellationToken).ConfigureAwait(false))
        {
            try
            {
                // Check live endpoint state before every delivered block, without re-enumerating devices.
                if (!isProcessSource || clock.Elapsed >= nextValidation)
                {
                    await CheckCurrentRouteAsync(endpointRoute, process, cancellationToken).ConfigureAwait(false);
                    if (isProcessSource) nextValidation = clock.Elapsed + TimeSpan.FromMilliseconds(500);
                }
            }
            catch
            {
                frame.Dispose();
                throw;
            }

            yield return frame;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            _disposed = true;
        }

        return _capture.DisposeAsync();
    }

    private static void ValidateProcessRoute(ProcessAudioCaptureSource? process)
    {
        if (process is null)
            throw new InvalidOperationException("The process audio source is incomplete.");
        if (!WasapiSystemAudioCapture.SupportsProcessLoopback)
            throw new PlatformNotSupportedException(WasapiSystemAudioCapture.ProcessLoopbackUnsupportedMessage);
        if (process.Mode == ProcessAudioCaptureMode.ExcludeProcessTree)
        {
            if (process.ProcessId != Environment.ProcessId)
                throw new InvalidOperationException("System sound must exclude Rokat's own process tree.");
        }
        else if (!TryGetSafeProcessName(process.ProcessId, out _))
        {
            throw new InvalidOperationException(
                "The selected process is unavailable or contains the conversation process.");
        }
    }

    private string? GetConversationOutput()
    {
        lock (_sync)
        {
            return _conversationOutputId;
        }
    }

    private async ValueTask CheckCurrentRouteAsync(EndpointRoute? endpointRoute, ProcessAudioCaptureSource? process,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (endpointRoute is not null)
                endpointRoute.Validate(GetConversationOutput());
            else
                await Task.Run(() => ValidateProcessRoute(process), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            throw new ScreenAudioRouteUnsafeException(error);
        }
    }

    private void SetConversationOutput(string? outputId)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _conversationOutputId = outputId;
        }
    }

    private static string? ResolveConversationOutput(MMDeviceCollection devices, string? outputId)
    {
        if (!AudioDeviceIdentity.TryGetWasapiEndpointId(outputId, out var candidate)) return null;

        for (int index = 0, deviceCount = devices.Count; index < deviceCount; index++)
        {
            using var device = devices[index];
            if (device.ID.Equals(candidate, StringComparison.OrdinalIgnoreCase)) return device.ID;
        }

        return null;
    }

    /// <summary>Owns the two render endpoints for a capture and checks their live state before each block.</summary>
    private sealed class EndpointRoute(string sourceId) : IDisposable
    {
        private const string UnknownOutput = "The conversation output cannot be resolved safely to a Windows endpoint.";
        private const string UnsafeSource = "Endpoint sound requires an active output separate from the conversation output.";
        private string? _outputId;
        private MMDevice? _source;
        private MMDevice? _output;

        public void Validate(string? outputId)
        {
            if (_output is null || !string.Equals(_outputId, outputId, StringComparison.OrdinalIgnoreCase))
            {
                if (!AudioDeviceIdentity.TryGetWasapiEndpointId(outputId, out var endpointId))
                    throw new InvalidOperationException(UnknownOutput);
                if (string.Equals(sourceId, endpointId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(UnsafeSource);

                using var enumerator = new MMDeviceEnumerator();
                _source ??= OpenRenderEndpoint(enumerator, sourceId, UnsafeSource);
                var previousOutput = _output;
                _output = OpenRenderEndpoint(enumerator, endpointId!, UnknownOutput);
                _outputId = outputId;
                previousOutput?.Dispose();
            }

            if (_output.State != DeviceState.Active) throw new InvalidOperationException(UnknownOutput);
            if (_source!.State != DeviceState.Active) throw new InvalidOperationException(UnsafeSource);
        }

        private static MMDevice OpenRenderEndpoint(MMDeviceEnumerator enumerator, string id, string errorMessage)
        {
            var device = enumerator.GetDevice(id);
            try
            {
                if (device.DataFlow != DataFlow.Render || !device.ID.Equals(id, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(errorMessage);
                return device;
            }
            catch
            {
                device.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            try { _output?.Dispose(); }
            finally { _source?.Dispose(); }
        }
    }

    private static bool TryGetSafeProcessName(uint processId, out string processName)
    {
        processName = string.Empty;
        if (processId == 0 || processId == Environment.ProcessId) return false;

        // Window ownership and process-loopback capture do not require opening the target process.
        // HasExited opens a handle with SYNCHRONIZE and can fail for protected applications;
        // use one complete snapshot for existence, display name and conversation-tree exclusion.
        // Including an ancestor (for example a shell that launched Rokat) would also capture Rokat's descendants.
        using var snapshot =
            PInvoke.CreateToolhelp32Snapshot_SafeHandle(CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPPROCESS, 0);
        if (snapshot.IsInvalid) return false;
        var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
        var parents = new Dictionary<uint, uint>();
        if (!PInvoke.Process32FirstW(snapshot, ref entry)) return false;
        do
        {
            parents[entry.th32ProcessID] = entry.th32ParentProcessID;
            if (entry.th32ProcessID == processId)
                processName = Path.GetFileNameWithoutExtension(entry.szExeFile.ToString());
        } while (PInvoke.Process32NextW(snapshot, ref entry));

        if (Marshal.GetLastPInvokeError() != 18 || !parents.ContainsKey(processId) ||
            !parents.ContainsKey(checked((uint)Environment.ProcessId))) return false; // ERROR_NO_MORE_FILES

        var current = checked((uint)Environment.ProcessId);
        var visited = new HashSet<uint>();
        while (current != 0 && visited.Add(current) && parents.TryGetValue(current, out current))
            if (current == processId)
                return false;
        return true;
    }
}
