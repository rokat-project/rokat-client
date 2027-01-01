using System.Text.Json.Serialization;
using Rokat.Client.Core.Files;
using Rokat.Client.Core.Text;

namespace Rokat.Client.Core;

/// <summary>Provides generated JSON metadata for persisted text state, history and file checkpoints.</summary>
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(Dictionary<string, Guid>))]
[JsonSerializable(typeof(Dictionary<Guid, LocalChannelReadState>))]
[JsonSerializable(typeof(TextSessionHistoryStore.ArchiveEntry))]
[JsonSerializable(typeof(SavedFileUpload))]
internal sealed partial class ClientCoreJsonContext : JsonSerializerContext;
