using System.Text.Json.Serialization;
using Rokat.GameActivity.Catalog;
using Rokat.GameActivity.Rpc;

namespace Rokat.GameActivity;

/// <summary>Supplies compile-time JSON metadata for the game catalog and local RPC protocol.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(CatalogEntry))]
[JsonSerializable(typeof(RpcActivityResponse))]
[JsonSerializable(typeof(RpcSubscriptionResponse))]
[JsonSerializable(typeof(RpcErrorResponse))]
internal sealed partial class GameActivityJsonContext : JsonSerializerContext;
