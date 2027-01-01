using System.Buffers;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Rokat.Media.Diagnostics;

namespace Rokat.Client.Application.Diagnostics;

/// <summary>Reads only bounded rolling diagnostic files and projects approved fields before returning them.</summary>
public static class SafeClientDiagnosticLogs
{
    public const string FilePrefix = "diagnostics-";

    private const int MaximumFiles = 7;
    private const int MaximumBytesPerFile = 3 * 1024 * 1024;
    private const int MaximumLineLength = 16384;
    private static readonly SearchValues<char> TimestampCharacters = SearchValues.Create("0123456789_");
    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");
    private static readonly string[] VideoMeasurements =
    [
        "InputGapMs", "QueueMs", "BitmapCopyMs", "UIWaitMs", "UIBindingsMs", "DisplayGapMs",
        "Gen2Collections", "Width", "Height"
    ];
    private static readonly string[] RestoreCounts = ["Connected", "PasswordRequired", "Failed"];
    private static readonly string[] DeliveryCounts = ["Acknowledged", "Skipped"];
    private static readonly string[] IceCandidateCounts = ["Host", "AllowedHost"];

    /// <summary>Returns at most the requested number of newest projected JSON events under a profile data directory.</summary>
    public static async Task<IReadOnlyList<string>> ReadRecentEntriesAsync(string dataDirectory, int count,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        if (count is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(count));
        var logDirectory = Path.Combine(Path.GetFullPath(dataDirectory), "logs");
        if (!Directory.Exists(logDirectory)) return [];

        var recent = new Queue<string>(count);
        foreach (var path in EnumerateRollingFiles(logDirectory).Order(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var source = OpenRollingFile(path);
            if (source is null) continue;
            await foreach (var entry in ReadProjectedEntriesAsync(source, cancellationToken).ConfigureAwait(false))
            {
                recent.Enqueue(entry);
                if (recent.Count > count) recent.Dequeue();
            }
        }
        return (string[])[.. recent];
    }

    /// <summary>Copies the same projected log events into a diagnostic archive without exposing raw log files.</summary>
    public static async Task<int> AddFilesAsync(ZipArchive archive, string logDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentException.ThrowIfNullOrWhiteSpace(logDirectory);
        if (!Directory.Exists(logDirectory)) return 0;
        var exported = 0;
        foreach (var path in EnumerateRollingFiles(logDirectory).OrderDescending(StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var source = OpenRollingFile(path);
            if (source is null) continue;
            await using var destination = await archive.CreateEntry("logs/" + Path.GetFileName(path),
                CompressionLevel.Fastest).OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var writer = new StreamWriter(destination, new UTF8Encoding(false), leaveOpen: true);
            await foreach (var entry in ReadProjectedEntriesAsync(source, cancellationToken).ConfigureAwait(false))
                await writer.WriteLineAsync(entry.AsMemory(), cancellationToken).ConfigureAwait(false);
            await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            exported++;
        }
        return exported;
    }

    private static FileStream? OpenRollingFile(string path)
    {
        var file = new FileInfo(path);
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length > MaximumBytesPerFile) return null;
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    private static async IAsyncEnumerable<string> ReadProjectedEntriesAsync(Stream source,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(source, Encoding.UTF8, leaveOpen: true);
        var buffer = new ArrayBufferWriter<byte>(256);
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.Length is 0 or > MaximumLineLength) continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                buffer.Clear();
                if (!ProjectSavedEntry(document.RootElement, buffer)) continue;
            }
            catch (JsonException)
            {
                // A rolling file can end with a partial line while the client appends an event.
                continue;
            }
            yield return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
    }

    private static IEnumerable<string> EnumerateRollingFiles(string directory) =>
        Directory.EnumerateFiles(directory, FilePrefix + "*.jsonl")
            .Where(path => IsRollingFile(Path.GetFileName(path)))
            .OrderDescending(StringComparer.Ordinal).Take(MaximumFiles);

    private static bool ProjectSavedEntry(JsonElement entry, IBufferWriter<byte> output)
    {
        if (entry.ValueKind != JsonValueKind.Object ||
            !entry.TryGetProperty("timeUtc", out var time) || time.ValueKind != JsonValueKind.String ||
            !time.TryGetDateTimeOffset(out var timestamp) || ReadField("category") is not
                ("application" or "clientFailure" or "screenCaptureBorder" or "screenGpuFallback" or
                "microphonePreparation" or "microphoneTest" or "savedServerRestore" or "voiceState" or
                "videoPreviewDelay" or "mediaDiagnosticsResumed" or "directMessageSync" or "directMessageDelivery" or
                "directCallIce" or "screenKeyframe" or "connectionRecovery") ||
            ReadField("level") is not ("Warning" or "Error" or "Fatal" or "Information" or "Debug" or "Verbose"))
            return false;

        using var writer = new Utf8JsonWriter(output);
        writer.WriteStartObject();
        writer.WriteString("timeUtc", timestamp.ToUniversalTime());
        writer.WriteString("category", ReadField("category"));
        writer.WriteString("level", ReadField("level"));
        foreach (var property in entry.EnumerateObject())
        {
            var value = property.Value;
            switch (property.Name)
            {
                case "eventId":
                case "captureId":
                    if (ReadIdentifier(property) is { } id) writer.WriteString(property.Name, id);
                    break;
                case "requestId":
                    if (value.ValueKind == JsonValueKind.String &&
                        DiagnosticRequestId.Normalize(value.GetString()) is { } requestId)
                        writer.WriteString("requestId", requestId);
                    break;
                case "stack" when value.ValueKind == JsonValueKind.Array:
                    writer.WriteStartArray("stack");
                    foreach (var frame in value.EnumerateArray().Take(24))
                        if (frame.ValueKind == JsonValueKind.String && frame.GetString() is { } method &&
                            IsSymbol(method, 256)) writer.WriteStringValue(method);
                    writer.WriteEndArray();
                    break;
                case "operation" or "exceptionType" or "apiError" or "errorType" or "sourceKind" or "stage" or
                    "outcome" or "accessStatus" or "reason" or "failureCode" or "state"
                    when ReadField("category") != "screenKeyframe" && value.ValueKind == JsonValueKind.String &&
                         value.GetString() is { } symbol &&
                         IsSymbol(symbol, 256, allowSpace: property.Name == "operation"):
                    writer.WriteString(property.Name, symbol);
                    break;
                case "action" when ReadField("category") == "screenKeyframe" &&
                                   value.ValueKind == JsonValueKind.String &&
                                   ScreenKeyframeDiagnostics.IsAllowedAction(value.GetString()):
                    writer.WriteString("action", value.GetString());
                    break;
                case "reason" when ReadField("category") == "screenKeyframe" &&
                                   value.ValueKind == JsonValueKind.String &&
                                   ScreenKeyframeDiagnostics.IsAllowedReason(value.GetString()):
                    writer.WriteString("reason", value.GetString());
                    break;
                case "encoderBackend" when ReadField("category") == "screenKeyframe" &&
                                           value.ValueKind == JsonValueKind.String &&
                                           ScreenKeyframeDiagnostics.IsAllowedBackend(value.GetString()):
                    writer.WriteString("encoderBackend", value.GetString());
                    break;
                case "nativeStatus" when ReadField("category") == "screenKeyframe" &&
                                         value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var nativeStatus):
                    writer.WriteNumber("nativeStatus", nativeStatus);
                    break;
                case "publisherSlot" when ReadField("category") == "screenKeyframe" &&
                                          value.ValueKind == JsonValueKind.Number &&
                                          value.TryGetInt32(out var publisherSlot) && publisherSlot is >= 0 and <= 31:
                    writer.WriteNumber("publisherSlot", publisherSlot);
                    break;
                case "rtpTime" or "captureRtpTime" when ReadField("category") == "screenKeyframe" &&
                                                        value.ValueKind == JsonValueKind.Number &&
                                                        value.TryGetUInt32(out var rtpTime):
                    writer.WriteNumber(property.Name, rtpTime);
                    break;
                case "hresult" when value.ValueKind == JsonValueKind.String && IsHexHResult(value.GetString()):
                    writer.WriteString("hresult", value.GetString());
                    break;
                case "httpStatus" when value.ValueKind == JsonValueKind.Number &&
                                       value.TryGetInt32(out var status) && status is >= 100 and <= 599:
                    writer.WriteNumber("httpStatus", status);
                    break;
                case "durationMs" when value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var elapsed) &&
                                       double.IsFinite(elapsed) && elapsed >= 0:
                    writer.WriteNumber("durationMs", elapsed);
                    break;
                case "count" when value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var count) && count >= 0:
                    writer.WriteNumber("count", count);
                    break;
                case "hasError" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    writer.WriteBoolean("hasError", value.GetBoolean());
                    break;
                case "local" or "privateAllowed" when ReadField("category") == "directCallIce" &&
                    value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    writer.WriteBoolean(property.Name, value.GetBoolean());
                    break;
                default:
                    if (value.ValueKind == JsonValueKind.Number &&
                        (property.Name == "hresult" || VideoMeasurements.Contains(property.Name, StringComparer.Ordinal) ||
                         RestoreCounts.Contains(property.Name, StringComparer.Ordinal) ||
                         DeliveryCounts.Contains(property.Name, StringComparer.Ordinal) ||
                         (ReadField("category") == "directCallIce" &&
                          IceCandidateCounts.Contains(property.Name, StringComparer.Ordinal))) &&
                        value.TryGetDouble(out var number) && double.IsFinite(number))
                        writer.WriteNumber(property.Name, number);
                    break;
            }
        }
        writer.WriteEndObject();
        return true;

        string? ReadField(string name) =>
            entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
    }

    private static string? ReadIdentifier(JsonProperty property) =>
        property.Value.ValueKind == JsonValueKind.String && Guid.TryParse(property.Value.GetString(), out var id)
            ? id.ToString("N") : null;

    private static bool IsRollingFile(string name)
    {
        const string suffix = ".jsonl";
        if (!name.StartsWith(FilePrefix, StringComparison.Ordinal) || !name.EndsWith(suffix, StringComparison.Ordinal))
            return false;
        var stamp = name.AsSpan(FilePrefix.Length, name.Length - FilePrefix.Length - suffix.Length);
        return stamp.Length is >= 8 and <= 16 &&
               stamp.IndexOfAnyExcept(TimestampCharacters) < 0;
    }

    private static bool IsSymbol(string value, int maxLength, bool allowSpace = false) =>
        value.Length > 0 && value.Length <= maxLength && value.All(character =>
            char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '+' or '<' or '>' or '`' ||
            allowSpace && character == ' ');

    private static bool IsHexHResult(string? value) => value is { Length: 10 } &&
        value.StartsWith("0x", StringComparison.Ordinal) &&
        value.AsSpan(2).IndexOfAnyExcept(HexDigits) < 0;
}
