using System.Text.Json;

namespace Rokat.Client.Core.Administration;

/// <summary>Keeps an ambiguous rule mutation idempotent while a changed draft becomes a new command.</summary>
public sealed class AutoModCommandAttempt
{
    private string? _fingerprint;
    private Guid _requestId;

    public AutoModRuleWriteRequest Prepare(AutoModRuleWriteRequest draft)
    {
        var fingerprint = JsonSerializer.Serialize(draft with { RequestId = Guid.Empty },
            AutoModJsonContext.Default.AutoModRuleWriteRequest);
        if (_fingerprint == fingerprint) return draft with { RequestId = _requestId };

        _fingerprint = fingerprint;
        _requestId = Guid.NewGuid();
        return draft with { RequestId = _requestId };
    }

    public void Confirm(Guid requestId)
    {
        if (_requestId != requestId) return;
        _fingerprint = null;
        _requestId = Guid.Empty;
    }
}

/// <summary>Provides reflection-free metadata for idempotent moderation command fingerprints.</summary>
[System.Text.Json.Serialization.JsonSerializable(typeof(AutoModRuleWriteRequest))]
internal sealed partial class AutoModJsonContext : System.Text.Json.Serialization.JsonSerializerContext;
