using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using NAudio.CoreAudioApi;
using Rokat.Media.Audio;

namespace Rokat.Platform.Windows.Diagnostics;

/// <summary>Reads a bounded, allowlisted snapshot of Windows hardware and Rokat crash events.</summary>
public static class WindowsDiagnosticData
{
    private static readonly System.Buffers.SearchValues<char> HexDigits = System.Buffers.SearchValues.Create("0123456789abcdefABCDEF");
    private const int MaximumOutputCharacters = 64 * 1024;
    private const int MaximumGpuCount = 4;
    private const int MaximumCrashCount = 30;
    private const string ProbeScript = """
        $ErrorActionPreference = 'SilentlyContinue'
        $ProgressPreference = 'SilentlyContinue'
        [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
        $result = [ordered]@{
            hardwareAvailable = $false
            cpuModel = $null
            totalMemoryBytes = $null
            availableMemoryBytes = $null
            gpus = @()
            crashEventsAvailable = $false
            crashes = @()
        }
        try {
            $cpu = Get-CimInstance -ClassName Win32_Processor | Select-Object -First 1
            $computer = Get-CimInstance -ClassName Win32_ComputerSystem | Select-Object -First 1
            $operatingSystem = Get-CimInstance -ClassName Win32_OperatingSystem | Select-Object -First 1
            if ($null -ne $cpu -or $null -ne $computer -or $null -ne $operatingSystem) {
                $result.hardwareAvailable = $true
            }
            if ($null -ne $cpu -and $cpu.Name -is [string]) {
                $result.cpuModel = $cpu.Name.Trim()
            }
            if ($null -ne $computer -and $null -ne $computer.TotalPhysicalMemory) {
                $result.totalMemoryBytes = [long]$computer.TotalPhysicalMemory
            }
            if ($null -ne $operatingSystem -and $null -ne $operatingSystem.FreePhysicalMemory) {
                $result.availableMemoryBytes = [long]$operatingSystem.FreePhysicalMemory * 1KB
            }
            $result.gpus = @(Get-CimInstance -ClassName Win32_VideoController |
                Select-Object -First 4 | ForEach-Object {
                    [ordered]@{
                        model = if ($_.Name -is [string]) { $_.Name.Trim() } else { $null }
                        driverVersion = if ($_.DriverVersion -is [string]) { $_.DriverVersion.Trim() } else { $null }
                    }
                })
        } catch {}
        try {
            $result.crashEventsAvailable = $true
            $events = @(Get-WinEvent -FilterXPath "*[System[Provider[@Name='Application Error'] and (EventID=1000) and TimeCreated[timediff(@SystemTime) <= 1209600000]] and EventData[Data[@Name='AppName']='Rokat.exe' or Data[@Name='AppName']='Rokat.Desktop.exe']]" -LogName 'Application' -MaxEvents 30 -ErrorAction Stop)
            $result.crashes = @($events | ForEach-Object {
                try {
                    $xml = [xml]$_.ToXml()
                    $data = @{}
                    foreach ($item in $xml.Event.EventData.Data) {
                        if ($null -ne $item.Name) { $data[[string]$item.Name] = [string]$item.'#text' }
                    }
                    $appName = [string]$data['AppName']
                    if ($appName -notin 'Rokat.exe', 'Rokat.Desktop.exe') { return }
                    $module = [IO.Path]::GetFileName([string]$data['ModuleName'])
                    if ($module -notmatch '^[A-Za-z0-9_.-]{1,128}$') { $module = $null }
                    $appVersion = [string]$data['AppVersion']
                    if ($appVersion -notmatch '^[A-Za-z0-9_.+-]{1,64}$') { $appVersion = $null }
                    $moduleVersion = [string]$data['ModuleVersion']
                    if ($moduleVersion -notmatch '^[A-Za-z0-9_.+-]{1,64}$') { $moduleVersion = $null }
                    $exceptionCode = [string]$data['ExceptionCode']
                    if ($exceptionCode -notmatch '^(0x)?[A-Fa-f0-9]{1,16}$') { $exceptionCode = $null }
                    [ordered]@{
                        timeUtc = $_.TimeCreated.ToUniversalTime().ToString('o')
                        eventId = [int]$_.Id
                        applicationVersion = $appVersion
                        moduleName = $module
                        moduleVersion = $moduleVersion
                        exceptionCode = $exceptionCode
                    }
                } catch {}
            } | Select-Object -First 30)
        } catch {
            $result.crashEventsAvailable = $_.FullyQualifiedErrorId -like 'NoMatchingEventsFound,*'
        }
        ConvertTo-Json -InputObject $result -Depth 5 -Compress
        """;

    /// <summary>Collects CPU, memory, graphics driver and recent application crash details when available.</summary>
    public static async Task<WindowsDiagnosticSnapshot> ReadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(ProbeScript);

        using var process = new Process();
        process.StartInfo = startInfo;
        try
        {
            if (!process.Start()) return WindowsDiagnosticSnapshot.Unavailable;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or
                                           InvalidOperationException)
        {
            return WindowsDiagnosticSnapshot.Unavailable;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var output = await outputTask.ConfigureAwait(false);
            await errorTask.ConfigureAwait(false);
            if (output.Length > MaximumOutputCharacters || string.IsNullOrWhiteSpace(output))
                return WindowsDiagnosticSnapshot.Unavailable;
            return Parse(output);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return WindowsDiagnosticSnapshot.Unavailable;
        }
        catch (JsonException)
        {
            return WindowsDiagnosticSnapshot.Unavailable;
        }
        finally
        {
            TryTerminate(process);
        }
    }

    private static WindowsDiagnosticSnapshot Parse(string output)
    {
        using var document = JsonDocument.Parse(output);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return WindowsDiagnosticSnapshot.Unavailable;
        var hardwareAvailable = ReadBoolean(root, "hardwareAvailable");
        var crashEventsAvailable = ReadBoolean(root, "crashEventsAvailable");
        var gpus = root.TryGetProperty("gpus", out var gpuArray) && gpuArray.ValueKind == JsonValueKind.Array
            ? gpuArray.EnumerateArray().Take(MaximumGpuCount)
                .Select(gpu => new WindowsGpuDiagnostic(ReadSafeText(gpu, "model", 256),
                    ReadSafeText(gpu, "driverVersion", 64)))
                .Where(gpu => gpu.Model is not null || gpu.DriverVersion is not null)
                .ToArray()
            : [];
        var crashes = root.TryGetProperty("crashes", out var crashArray) && crashArray.ValueKind == JsonValueKind.Array
            ? crashArray.EnumerateArray().Take(MaximumCrashCount).Select(ReadCrash)
                .Where(crash => crash is not null).Cast<WindowsCrashDiagnostic>().ToArray()
            : [];
        var hardware = new WindowsHardwareDiagnostic(
            hardwareAvailable ? ReadSafeText(root, "cpuModel", 256) : null,
            hardwareAvailable ? ReadPositiveInt64(root, "totalMemoryBytes") : null,
            hardwareAvailable ? ReadPositiveInt64(root, "availableMemoryBytes") : null,
            hardwareAvailable ? gpus : []);
        return new WindowsDiagnosticSnapshot(hardware, crashes, hardwareAvailable, crashEventsAvailable);
    }

    private static WindowsCrashDiagnostic? ReadCrash(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("timeUtc", out var timeValue) || timeValue.ValueKind != JsonValueKind.String ||
            !DateTimeOffset.TryParse(timeValue.GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time))
            return null;
        var eventId = ReadPositiveInt64(element, "eventId");
        if (eventId is null or <= 0 or > 65535) return null;
        var moduleName = ReadSafeText(element, "moduleName", 128);
        if (moduleName is not null && !moduleName.All(character =>
                char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '-')) moduleName = null;
        return new WindowsCrashDiagnostic(time, (int)eventId.Value,
            ReadSafeText(element, "applicationVersion", 64), moduleName,
            ReadSafeText(element, "moduleVersion", 64), ReadHexCode(element, "exceptionCode"));
    }

    private static string? ReadHexCode(JsonElement element, string name)
    {
        var value = ReadSafeText(element, name, 18);
        if (value is null) return null;
        var hex = value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? value.AsSpan(2) : value.AsSpan();
        return hex.Length is > 0 and <= 16 && hex.IndexOfAnyExcept(HexDigits) < 0
            ? value
            : null;
    }

    private static string? ReadSafeText(JsonElement element, string name, int maximumLength)
    {
        if (!element.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString()?.Trim();
        return !string.IsNullOrEmpty(text) && text.Length <= maximumLength &&
               text.All(character => !char.IsControl(character))
            ? text
            : null;
    }

    private static long? ReadPositiveInt64(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out var number) && number >= 0
            ? number
            : null;

    private static bool ReadBoolean(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False && value.GetBoolean();

    /// <summary>Reports the selected WASAPI mix formats and active device counts without names or IDs.</summary>
    public static WindowsAudioDiagnostic ReadAudio(string inputId, string outputId)
    {
        using var enumerator = new MMDeviceEnumerator();
        return new WindowsAudioDiagnostic(ReadEndpoint(DataFlow.Capture, inputId),
            ReadEndpoint(DataFlow.Render, outputId));

        WindowsAudioEndpointDiagnostic ReadEndpoint(DataFlow flow, string id)
        {
            var useDefault = id.Equals("default", StringComparison.OrdinalIgnoreCase);
            using var endpoints = enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active);
            var count = endpoints.Count;
            var isWasapi = AudioDeviceIdentity.TryGetWasapiEndpointId(id, out var endpointId);
            if (!useDefault && !isWasapi)
                return new WindowsAudioEndpointDiagnostic("otherBackend", count);
            try
            {
                using var endpoint = useDefault
                    ? enumerator.GetDefaultAudioEndpoint(flow, Role.Console)
                    : enumerator.GetDevice(endpointId!);
                using var client = endpoint.CreateAudioClient();
                var format = client.MixFormat;
                return new WindowsAudioEndpointDiagnostic(useDefault ? "default" : "selected", count,
                    format.SampleRate, format.Channels, format.BitsPerSample);
            }
            catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException)
            {
                return new WindowsAudioEndpointDiagnostic(useDefault ? "defaultUnavailable" : "selectedUnavailable",
                    count);
            }
        }
    }

    private static void TryTerminate(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }
}

public sealed record WindowsDiagnosticSnapshot(
    WindowsHardwareDiagnostic Hardware,
    IReadOnlyList<WindowsCrashDiagnostic> Crashes,
    bool HardwareAvailable,
    bool CrashEventsAvailable)
{
    public static WindowsDiagnosticSnapshot Unavailable { get; } = new(
        new WindowsHardwareDiagnostic(null, null, null, []), [], false, false);
}

public sealed record WindowsHardwareDiagnostic(
    string? CpuModel,
    long? TotalMemoryBytes,
    long? AvailableMemoryBytes,
    IReadOnlyList<WindowsGpuDiagnostic> Gpus);

public sealed record WindowsGpuDiagnostic(string? Model, string? DriverVersion);

public sealed record WindowsCrashDiagnostic(
    DateTimeOffset TimeUtc,
    int EventId,
    string? ApplicationVersion,
    string? ModuleName,
    string? ModuleVersion,
    string? ExceptionCode);

public sealed record WindowsAudioDiagnostic(WindowsAudioEndpointDiagnostic Input, WindowsAudioEndpointDiagnostic Output);

public sealed record WindowsAudioEndpointDiagnostic(string Selection, int ActiveEndpoints, int? SampleRate = null,
    int? Channels = null, int? BitsPerSample = null);
