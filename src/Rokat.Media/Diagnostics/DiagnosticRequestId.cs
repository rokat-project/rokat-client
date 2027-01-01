namespace Rokat.Media.Diagnostics;

/// <summary>Accepts only known opaque request identifiers before client diagnostics record or export them.</summary>
public static class DiagnosticRequestId
{
    public static string? Normalize(string? value)
    {
        if (value is null) return null;
        switch (value.Length)
        {
            case 36 when Guid.TryParseExact(value, "D", out _):
            case 32 when value.All(Uri.IsHexDigit):
                return value;

            // Kestrel's default connection/request identifier is base32-counter : hex-counter.
            case 22 when value[13] == ':' &&
                         value[..13].All(character => character is >= '0' and <= '9' or >= 'A' and <= 'V') &&
                         value[14..].All(character => character is >= '0' and <= '9' or >= 'A' and <= 'F'):
                return value;
            default:
                return null;
        }
    }
}
