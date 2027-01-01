using System.Text.Json.Serialization;

namespace Rokat.Media.Pion;

public sealed record PionDirectIceServer(IReadOnlyList<string> Urls,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Username = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Credential = null);

public sealed record PionDirectIceCandidate(string Candidate, string UsernameFragment);

public delegate Task PionAddIceCandidate(PionDirectIceCandidate candidate, CancellationToken cancellationToken);

public sealed record PionDirectCall(Guid PeerId, string? RemoteOffer, IReadOnlyList<PionDirectIceServer> IceServers,
    Func<string, CancellationToken, Task<string?>> ExchangeDescription, Action<PionDirectIceCandidate> LocalCandidate,
    Action<PionAddIceCandidate> CandidateReady, Action<bool?> RouteChanged, string? LanServerHost = null);
