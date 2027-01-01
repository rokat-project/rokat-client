using Rokat.Media.Pion;

namespace Rokat.Client.Core.DirectMessages;

/// <summary>Resolves call endpoints and applies the same candidate restrictions as direct file transfers.</summary>
public sealed class DirectMessageCallIce
{
    private readonly DirectMessageDataChannelSession.ResolvedIceConfiguration _configuration;

    private DirectMessageCallIce(DirectMessageDataChannelSession.ResolvedIceConfiguration configuration,
        IReadOnlyList<PionDirectIceServer> servers)
    {
        _configuration = configuration;
        Servers = servers;
    }

    public IReadOnlyList<PionDirectIceServer> Servers { get; }
    public string? LanServerHost => _configuration.Policy?.ServerHost;

    public static async Task<DirectMessageCallIce> CreateAsync(DirectMessageCapabilityDto capabilities,
        CancellationToken token, Uri? authenticatedOrigin = null)
    {
        Uri.TryCreate(capabilities.StunUrl, UriKind.Absolute, out var stun);
        var turn = capabilities.TurnServer;
        var configuration = await DirectMessageDataChannelSession.ResolveIceConfigurationAsync(stun, turn?.Urls,
            turn?.Username, turn?.Credential, turn?.RelayPortMin, turn?.RelayPortMax, token, authenticatedOrigin)
            .ConfigureAwait(false);
        var servers = configuration.ServerUris.Select(endpoint =>
        {
            var uri = new Uri(endpoint);
            var address = $"{uri.Scheme}:{uri.Host}:{uri.Port}";
            return uri.Scheme == "stun"
                ? new PionDirectIceServer([address])
                : new PionDirectIceServer([address + "?transport=udp"], turn!.Username, turn.Credential);
        }).ToList();
        return new DirectMessageCallIce(configuration, servers);
    }

    public string FilterDescription(string description, out int hostCandidates, out int allowedHostCandidates)
    {
        hostCandidates = 0;
        allowedHostCandidates = 0;
        var result = new System.Text.StringBuilder(description.Length);
        foreach (var raw in description.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith("a=remote-candidates:", StringComparison.OrdinalIgnoreCase))
                continue;
            if (line.StartsWith("a=candidate:", StringComparison.OrdinalIgnoreCase))
            {
                var host = line.Contains(" typ host ", StringComparison.OrdinalIgnoreCase) ||
                    line.EndsWith(" typ host", StringComparison.OrdinalIgnoreCase);
                if (host) hostCandidates++;
                if (!DirectMessageIceCandidatePolicy.IsAllowedCandidate(line, _configuration.TurnEnabled, _configuration.RelayAddresses,
                        _configuration.RelayPortMin, _configuration.RelayPortMax, _configuration.Policy)) continue;
                if (host) allowedHostCandidates++;
            }
            result.Append(line).Append("\r\n");
        }

        return result.ToString();
    }

    public bool AllowsCandidate(string candidate) => DirectMessageIceCandidatePolicy.IsAllowedCandidate(candidate,
        _configuration.TurnEnabled, _configuration.RelayAddresses,
        _configuration.RelayPortMin, _configuration.RelayPortMax, _configuration.Policy);

    public static string GetIceUsernameFragment(string description)
    {
        string? usernameFragment = null;
        foreach (var line in description.Split('\n'))
        {
            var value = line.TrimEnd('\r');
            if (!value.StartsWith("a=ice-ufrag:", StringComparison.OrdinalIgnoreCase)) continue;
            var current = value[12..];
            if (current.Length is < 4 or > 256 || current.Any(char.IsWhiteSpace))
                throw new InvalidDataException("The direct-call ICE username fragment is invalid.");
            if (usernameFragment is not null && !string.Equals(usernameFragment, current, StringComparison.Ordinal))
                throw new InvalidDataException("The direct-call SDP contains multiple ICE generations.");
            usernameFragment = current;
        }

        return usernameFragment ?? throw new InvalidDataException("The direct-call SDP has no ICE username fragment.");
    }
}
