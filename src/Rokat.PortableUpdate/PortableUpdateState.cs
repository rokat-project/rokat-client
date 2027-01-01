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
    string? SuccessfulUpdateId = null);

/// <summary>Records the files installed from a verified archive.</summary>
public sealed record PortableUpdateReceipt(PortableUpdateFile[] Files);

/// <summary>Identifies one installed file by its relative path and content hash.</summary>
public sealed record PortableUpdateFile(string Path, string Sha256);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PortableUpdateState))]
[JsonSerializable(typeof(PortableUpdateReceipt))]
[JsonSerializable(typeof(string[]))]
internal partial class PortableUpdateJson : JsonSerializerContext;
