using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Rokat.Contracts.Protocol;

namespace Rokat.Media.Pion;

/// <summary>Immutable, authenticated application-origin scope for a single media session.</summary>
public sealed class LanMediaPolicy
{
    private readonly IPNetwork[] _networks;
    private readonly IPAddress? _server;

    private LanMediaPolicy(IPAddress? server)
    {
        _server = server;
        _networks = server is null ? [] : NetworkInterface.GetAllNetworkInterfaces()
            .Where(item => item.OperationalStatus == OperationalStatus.Up)
            .SelectMany(item => item.GetIPProperties().UnicastAddresses)
            .Where(item => item.Address.AddressFamily == AddressFamily.InterNetwork &&
                           item.PrefixLength is >= 8 and <= 30 && ClientApplicationAddressPolicy.IsLanAddress(item.Address))
            .Select(item => new IPNetwork(NetworkBase(item.Address, item.PrefixLength), item.PrefixLength))
            .Where(network => ContainsHost(network, server))
            .ToArray();
    }

    public static LanMediaPolicy FromOrigin(Uri? authenticatedOrigin) => new(
        authenticatedOrigin is not null && ClientApplicationAddressPolicy.IsLanHost(authenticatedOrigin)
            ? IPAddress.Parse(authenticatedOrigin.IdnHost) : null);
    public string? ServerHost => _server?.ToString();
    public bool AllowsEndpoint(Uri endpoint) => _server is null
        ? ServerAddressPolicy.IsSupportedHost(endpoint)
        : ClientApplicationAddressPolicy.IsLanHost(endpoint) && endpoint.IdnHost == ServerHost;
    public Task<bool> AllowsEndpointAsync(Uri endpoint, CancellationToken token) => _server is null
        ? ServerAddressPolicy.IsSupportedHostAsync(endpoint, token)
        : Task.FromResult(AllowsEndpoint(endpoint));
    public bool AllowsEndpointAddress(IPAddress address) => _server is null
        ? ServerAddressPolicy.IsSupportedAddress(address) : Normalize(address).Equals(_server);
    public bool AllowsPeer(IPAddress address) => _server is null ? ServerAddressPolicy.IsSupportedAddress(address)
        : ClientApplicationAddressPolicy.IsLanAddress(Normalize(address)) &&
          (Normalize(address).Equals(_server) || _networks.Any(network => ContainsHost(network, Normalize(address))));

    private static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
    private static IPAddress NetworkBase(IPAddress address, int prefix)
    {
        var value = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
        var bytes = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, value & (uint.MaxValue << (32 - prefix)));
        return new IPAddress(bytes);
    }
    private static bool ContainsHost(IPNetwork network, IPAddress address)
    {
        if (!network.Contains(address)) return false;
        var first = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(network.BaseAddress.GetAddressBytes());
        var last = first | (uint.MaxValue >> network.PrefixLength);
        var current = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes());
        var baseBytes = network.BaseAddress.GetAddressBytes();
        int privateBits = baseBytes[0] == 10 ? 8 : baseBytes[0] == 172 && baseBytes[1] is >= 16 and <= 31 ? 12
            : baseBytes[0] == 192 && baseBytes[1] == 168 ? 16 : 33;
        return network.PrefixLength >= privateBits && current > first && current < last;
    }
}
