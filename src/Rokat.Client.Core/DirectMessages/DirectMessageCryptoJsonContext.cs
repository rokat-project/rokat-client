using System.Text.Json.Serialization;

namespace Rokat.Client.Core.DirectMessages;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(CreateAccountRequest))]
[JsonSerializable(typeof(ReplenishKeysRequest))]
[JsonSerializable(typeof(ResetPreKeysRequest))]
[JsonSerializable(typeof(CreateOutboundSessionRequest))]
[JsonSerializable(typeof(CreateInboundSessionRequest))]
[JsonSerializable(typeof(EncryptRequest))]
[JsonSerializable(typeof(DecryptRequest))]
[JsonSerializable(typeof(DirectMessageCryptoResponse))]
[JsonSerializable(typeof(DirectMessageAccountBundle))]
[JsonSerializable(typeof(DirectMessagePublicIdentity))]
[JsonSerializable(typeof(DirectMessagePreKey))]
[JsonSerializable(typeof(EncryptedDirectMessage))]
[JsonSerializable(typeof(DecryptedDirectMessage))]
internal sealed partial class DirectMessageCryptoJsonContext : JsonSerializerContext;
