using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Rokat.Client.Transport.Generated;

namespace Rokat.Client.Transport.Http;

/// <summary>Uses API-generator metadata for JSON operations without runtime type discovery.</summary>
internal static class GeneratedApiJson
{
    public static byte[] SerializeToUtf8Bytes<T>(T value)
    {
        return JsonSerializer.SerializeToUtf8Bytes(value, GetTypeInfo<T>());
    }

    public static string Serialize<T>(T value)
    {
        return JsonSerializer.Serialize(value, GetTypeInfo<T>());
    }

    public static T? Deserialize<T>(string json)
    {
        return JsonSerializer.Deserialize(json, GetTypeInfo<T>());
    }

    public static ValueTask<T?> DeserializeAsync<T>(Stream stream, CancellationToken cancellationToken)
    {
        return JsonSerializer.DeserializeAsync(stream, GetTypeInfo<T>(), cancellationToken);
    }

    public static T? Deserialize<T>(ReadOnlySpan<byte> json)
    {
        return JsonSerializer.Deserialize(json, GetTypeInfo<T>());
    }

    private static JsonTypeInfo<T> GetTypeInfo<T>()
    {
        return (JsonTypeInfo<T>)AppApiJsonContext.Default.GetTypeInfo(typeof(T))!;
    }
}
