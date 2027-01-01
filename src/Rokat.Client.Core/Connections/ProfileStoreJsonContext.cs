using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rokat.Client.Core.Connections;

/// <summary>Provides reflection-free metadata for the encrypted profile store payload.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ProfileVaultContents))]
[JsonSerializable(typeof(ServerTrustPin[]))]
internal sealed partial class ProfileStoreJsonContext : JsonSerializerContext;
