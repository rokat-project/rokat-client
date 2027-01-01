using System.Text.Json.Serialization;

namespace Rokat.Client.Core.DirectMessages;

public enum DirectMessageFileSignalKind
{
    Offer,
    Answer,
    Candidate,
    Accept,
    Reject,
    Cancel,
    Finished,
    SkipFile
}

public sealed record DirectFileDescriptor(Guid Id, string Name, long Size);

public sealed record DirectMessageFileSignal(
    Guid TransferId,
    DirectMessageFileSignalKind Kind,
    DirectFileDescriptor[]? Files = null,
    string? TransferKey = null,
    string? Description = null,
    string? Candidate = null,
    string? Mid = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? AcceptedFiles { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FileIndex { get; init; }
}
