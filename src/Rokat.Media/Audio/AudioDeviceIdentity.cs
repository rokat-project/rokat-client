namespace Rokat.Media.Audio;

/// <summary>Compares persistent backend-qualified audio endpoint identifiers safely.</summary>
public static class AudioDeviceIdentity
{
    public static bool TryGetWasapiEndpointId(string? deviceId, out string? endpointId)
    {
        endpointId = null;
        const string prefix = "Wasapi:";
        if (deviceId is null || !deviceId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var candidate = deviceId[prefix.Length..];
        if (candidate.Length is < 1 or >= 64 ||
            candidate.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)))
            return false;
        endpointId = candidate;
        return true;
    }

    public static bool Matches(string? first, string? second)
    {
        return TryGetWasapiEndpointId(first, out var firstEndpoint) &&
               TryGetWasapiEndpointId(second, out var secondEndpoint)
            ? string.Equals(firstEndpoint, secondEndpoint, StringComparison.OrdinalIgnoreCase)
            : string.Equals(first, second, StringComparison.Ordinal);
    }
}
