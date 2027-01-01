using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Rokat.Desktop.ViewModels.Administration;

/// <summary>Retains request IDs for retries of the same serialized mutation.</summary>
internal sealed class BotMutationAttempts
{
    private readonly Dictionary<string, (string Payload, Guid Id)> _attempts = [];

    public Guid GetOrCreate<T>(string operation, T payload, JsonTypeInfo<T> typeInfo)
    {
        var serialized = JsonSerializer.Serialize(payload, typeInfo);
        if (_attempts.TryGetValue(operation, out var previous) && previous.Payload == serialized)
            return previous.Id;

        var id = Guid.NewGuid();
        _attempts[operation] = (serialized, id);
        return id;
    }

    public void Remove(string operation) => _attempts.Remove(operation);
}
