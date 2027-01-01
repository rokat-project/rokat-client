using System.Diagnostics;
using System.Text;
using Rokat.Client.Core.Connections;

namespace Rokat.Platform.Windows.Connections;

/// <summary>Reads raw Windows hardware identifiers from the host.</summary>
public interface IWindowsHardwareValueSource
{
    Task<IReadOnlyDictionary<HardwareComponentKind, IReadOnlyList<string>>> ReadAsync(
        CancellationToken cancellationToken = default);
}

/// <summary>Collects stable Windows hardware identifiers behind the client platform boundary.</summary>
public sealed class WindowsHardwareFingerprintProvider(IWindowsHardwareValueSource? valueSource = null)
    : IHardwareFingerprintProvider
{
    private readonly IWindowsHardwareValueSource _valueSource = valueSource ?? new WindowsManagementHardwareValueSource();
    private readonly bool _usesWindowsSource = valueSource is null;

    public async Task<HardwareFingerprint> GetAsync(CancellationToken cancellationToken = default)
    {
        if (_usesWindowsSource && !OperatingSystem.IsWindows())
            return new HardwareFingerprint(HardwarePlatform.Windows, []);

        var values = await _valueSource.ReadAsync(cancellationToken).ConfigureAwait(false);
        var components = values
            .Where(pair => HardwareFingerprintPolicy.IsSupported(pair.Key))
            .SelectMany(pair => pair.Value.Select(value =>
                new HardwareComponent(pair.Key, HardwareFingerprintPolicy.NormalizeValue(value))))
            .Where(component => component.Value is not null)
            .GroupBy(component => component.Kind)
            .Select(group => group.First())
            .OrderBy(component => SortOrder(component.Kind))
            .ThenBy(component => component.Kind)
            .ToArray();
        return new HardwareFingerprint(components);
    }

    private static int SortOrder(HardwareComponentKind kind)
    {
        return kind switch
        {
            HardwareComponentKind.BiosUuid => 0,
            HardwareComponentKind.BaseboardSerial => 1,
            HardwareComponentKind.TpmId => 2,
            HardwareComponentKind.CpuId => 3,
            HardwareComponentKind.PhysicalDiskSerial => 4,
            HardwareComponentKind.MemorySerial => 5,
            _ => 100
        };
    }
}

/// <summary>Reads the TPM through CNG and other hardware through a bounded PowerShell probe.</summary>
internal sealed class WindowsManagementHardwareValueSource : IWindowsHardwareValueSource
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);
    private static readonly Lock TpmProbeGate = new();
    private static Task<string?>? _tpmProbe;

    private const string ProbeScript = """
                                       $ErrorActionPreference = 'SilentlyContinue'
                                       function emit($name, $value) {
                                           if ($null -ne $value) {
                                               $text = ([string]$value).Trim()
                                               if ($text.Length -gt 0) { Write-Output ($name + "`t" + $text) }
                                           }
                                       }
                                       try { emit 'bios_uuid' ((Get-CimInstance Win32_ComputerSystemProduct | Select-Object -First 1 -ExpandProperty UUID)) } catch { }
                                       try { emit 'baseboard_serial' ((Get-CimInstance Win32_BaseBoard | Select-Object -First 1 -ExpandProperty SerialNumber)) } catch { }
                                       try { emit 'cpu_id' ((Get-CimInstance Win32_Processor | Select-Object -First 1 -ExpandProperty ProcessorId)) } catch { }
                                       try { Get-CimInstance Win32_DiskDrive | Where-Object { $_.SerialNumber } | Sort-Object Index | ForEach-Object { emit 'disk_serial' $_.SerialNumber } } catch { }
                                       try { Get-CimInstance Win32_PhysicalMemory | Where-Object { $_.SerialNumber } | Sort-Object DeviceLocator | ForEach-Object { emit 'memory_serial' $_.SerialNumber } } catch { }
                                       """;

    public async Task<IReadOnlyDictionary<HardwareComponentKind, IReadOnlyList<string>>> ReadAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var tpmIdTask = TryReadTpmIdAsync(cancellationToken);
        var values = await ReadManagementValuesAsync(cancellationToken).ConfigureAwait(false);
        if (await tpmIdTask.ConfigureAwait(false) is { } tpmId)
            values[HardwareComponentKind.TpmId] = [tpmId];
        return values;
    }

    private static async Task<string?> TryReadTpmIdAsync(CancellationToken cancellationToken)
    {
        Task<string?> probe;
        lock (TpmProbeGate)
        {
            // Timing out a caller does not stop the native call. Share it while it is still running.
            if (_tpmProbe is null or { IsCompleted: true })
                _tpmProbe = Task.Run(WindowsTpmFingerprint.TryRead, CancellationToken.None);
            probe = _tpmProbe;
        }

        try
        {
            return await probe.WaitAsync(ProbeTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    private static async Task<Dictionary<HardwareComponentKind, IReadOnlyList<string>>> ReadManagementValuesAsync(
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(ProbeScript);

        using var process = new Process();
        process.StartInfo = startInfo;
        process.EnableRaisingEvents = true;
        try
        {
            if (!process.Start()) return new Dictionary<HardwareComponentKind, IReadOnlyList<string>>();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return new Dictionary<HardwareComponentKind, IReadOnlyList<string>>();
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            var outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            // Drain stderr as well; an unavailable CIM class can otherwise fill the pipe and hang.
            var errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var output = await outputTask.ConfigureAwait(false);
            await errorTask.ConfigureAwait(false);
            return ParseOutput(output);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new Dictionary<HardwareComponentKind, IReadOnlyList<string>>();
        }
        finally
        {
            TryTerminate(process);
        }
    }

    private static Dictionary<HardwareComponentKind, IReadOnlyList<string>> ParseOutput(string output)
    {
        var values = new Dictionary<HardwareComponentKind, List<string>>();
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf('\t');
            if (separator <= 0 || separator == line.Length - 1) continue;
            var name = line[..separator];
            var value = line[(separator + 1)..].Trim();
            if (value.Length == 0) continue;
            if (!TryParseKind(name, out var kind)) continue;
            if (!values.TryGetValue(kind, out var list)) values[kind] = list = [];
            list.Add(value);
        }

        return values.ToDictionary(pair => pair.Key, IReadOnlyList<string> (pair) => pair.Value);
    }

    private static bool TryParseKind(string name, out HardwareComponentKind kind)
    {
        kind = HardwareFingerprintPolicy.ParseKind(name);
        return kind != HardwareComponentKind.Unknown;
    }

    private static void TryTerminate(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(true);
        }
        catch (InvalidOperationException exception)
        {
            Trace.WriteLine($"Hardware probe process was already closed: {exception.Message}");
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            Trace.WriteLine($"Hardware probe could not be terminated: {exception.Message}");
        }
    }
}
