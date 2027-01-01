using System.Text.Json.Serialization;

namespace Rokat.PortableUpdate;

/// <summary>Persistent state for switching between complete portable installations.</summary>
public sealed record PortableUpdateState(
    int Format,
    string Current,
    string? Previous = null,
    string? Pending = null,
    string? AttemptToken = null,
    int? AttemptPid = null,
    long? AttemptStartTicks = null,
    string? StagedVersion = null,
    string? FailedVersion = null,
    string? PendingDataDirectory = null,
    string? SuccessfulVersion = null,
    string? SuccessfulUpdateId = null)
{
    // A trial may be resumed by another process. Its intent is separate from the last committed result.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? PendingManualRestore { get; init; }

    // Older installations recorded only FailedVersion, which also prevents an automatic retry.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? WasManualRestore { get; init; }
}

/// <summary>Records the files installed from a verified archive.</summary>
public sealed record PortableUpdateReceipt(PortableUpdateFile[] Files);

/// <summary>Identifies one installed file by its relative path and content hash.</summary>
public sealed record PortableUpdateFile(string Path, string Sha256);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PortableUpdateState))]
[JsonSerializable(typeof(PortableUpdateReceipt))]
[JsonSerializable(typeof(string[]))]
internal partial class PortableUpdateJson : JsonSerializerContext;
