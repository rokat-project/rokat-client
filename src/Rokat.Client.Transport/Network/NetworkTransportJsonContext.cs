using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rokat.Client.Transport.Network;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(NetworkCardDto))]
[JsonSerializable(typeof(ServerCatalogQuery))]
[JsonSerializable(typeof(ServerCatalogPage))]
[JsonSerializable(typeof(ListingReport))]
internal partial class NetworkTransportJsonContext : JsonSerializerContext;
