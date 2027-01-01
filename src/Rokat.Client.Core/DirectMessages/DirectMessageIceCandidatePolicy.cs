using System.Net;
using System.Text;
using Rokat.Media.Pion;

namespace Rokat.Client.Core.DirectMessages;

/// <summary>Applies the direct-message ICE candidate and TURN URI safety policy.</summary>
internal static class DirectMessageIceCandidatePolicy
{
    internal static bool IsAllowedCandidate(string candidate, bool turnEnabled,
        IReadOnlySet<IPAddress> relayAddresses, int? relayPortMin, int? relayPortMax, LanMediaPolicy? policy = null)
    {
        var value = candidate.Trim();
        if (Encoding.UTF8.GetByteCount(value) > 2048) return false;
        if (value.StartsWith("a=", StringComparison.OrdinalIgnoreCase)) value = value[2..];
        var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 8 || !parts[0].StartsWith("candidate:", StringComparison.OrdinalIgnoreCase) ||
            !parts[6].Equals("typ", StringComparison.OrdinalIgnoreCase) || !IPAddress.TryParse(parts[4], out var address) ||
            !ushort.TryParse(parts[5], System.Globalization.NumberStyles.None, null, out var port) || port == 0)
            return false;

        address = NormalizeAddress(address);
        if (!(policy?.AllowsPeer(address) ?? ServerAddressPolicy.IsSupportedAddress(address))) return false;
        if (parts[7].Equals("relay", StringComparison.OrdinalIgnoreCase))
            return turnEnabled && IsValidTurnRelayRange(relayPortMin, relayPortMax) &&
                   relayAddresses.Contains(address) && parts[2].Equals("udp", StringComparison.OrdinalIgnoreCase) &&
                   port >= relayPortMin && port <= relayPortMax;

        if (!parts[7].Equals("host", StringComparison.OrdinalIgnoreCase) &&
            !parts[7].Equals("srflx", StringComparison.OrdinalIgnoreCase) &&
            !parts[7].Equals("prflx", StringComparison.OrdinalIgnoreCase)) return false;

        return true;
    }

    // A local host interface can be private when the remote route is public.
    // It is never advertised to the peer as a candidate.
    internal static bool IsAllowedLocalCandidate(string candidate, bool turnEnabled,
        IReadOnlySet<IPAddress> relayAddresses, int? relayPortMin, int? relayPortMax, LanMediaPolicy? policy = null)
    {
        if (IsAllowedCandidate(candidate, turnEnabled, relayAddresses, relayPortMin, relayPortMax, policy)) return true;
        if (policy?.ServerHost is not null) return false;
        var value = candidate.Trim();
        if (Encoding.UTF8.GetByteCount(value) > 2048) return false;
        if (value.StartsWith("a=", StringComparison.OrdinalIgnoreCase)) value = value[2..];
        var parts = value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 8 && parts[0].StartsWith("candidate:", StringComparison.OrdinalIgnoreCase) &&
               parts[6].Equals("typ", StringComparison.OrdinalIgnoreCase) &&
               parts[7].Equals("host", StringComparison.OrdinalIgnoreCase) &&
               ushort.TryParse(parts[5], System.Globalization.NumberStyles.None, null, out var port) && port != 0 &&
               IPAddress.TryParse(parts[4], out var address) && ServerAddressPolicy.IsPrivateNetworkAddress(address);
    }

    internal static bool IsValidTurnRelayRange(int? minimum, int? maximum) =>
        minimum is >= 1 and <= 65535 && maximum is >= 1 and <= 65535 && minimum <= maximum;

    internal static bool IsUsableTurnCredential(string? username, string? credential) =>
        !string.IsNullOrWhiteSpace(username) && !string.IsNullOrWhiteSpace(credential) &&
        Encoding.UTF8.GetByteCount(username) <= 512 && Encoding.UTF8.GetByteCount(credential) <= 2048 &&
        !username.Contains(':') && !username.Any(char.IsControl) && !credential.Any(char.IsControl);

    internal static string BuildAuthenticatedTurnUri(Uri uri, IPAddress address, string username, string credential)
    {
        // Pin the address accepted by the managed network policy before opening the Pion connection.
        var host = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? $"[{address}]" : address.ToString();
        return $"turn://{Uri.EscapeDataString(username)}:{Uri.EscapeDataString(credential)}@{host}:{uri.Port}?transport=udp";
    }

    internal static IPAddress NormalizeAddress(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
