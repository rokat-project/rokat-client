using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Security.Cryptography;
using Rokat.Contracts.Transport;
using Rokat.Client.Core.Connections;

namespace Rokat.Client.Core.Transport;

/// <summary>Separates anonymous discovery from identity-bound, independently retired authenticated pools.</summary>
public static class ServerHttpTransport
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<Uri, Scope> Origins = [];
    private static readonly Dictionary<Guid, string> Keys = [];
    private static readonly Dictionary<Uri, ServerTrustChange> PendingChanges = [];
    private static readonly HashSet<Uri> ChangedOrigins = [];
    private static readonly HashSet<Scope> Attempts = [];
    private static readonly HttpRequestOptionsKey<ServerRequestAuthority> RequestAuthority = new("Rokat.RequestAuthority");
    private const string AliasPrefix = "rokat-local-v1.";
    private const int MaximumAliasesPerScope = 16384;

    private sealed class Scope(Uri origin, ServerIdentity identity)
    {
        public readonly Uri Origin = origin;
        public readonly ServerIdentity Identity = identity;
        public readonly Guid Generation = Guid.NewGuid();
        public readonly CancellationTokenSource Lifetime = new();
        public readonly HashSet<HttpMessageInvoker> Pools = [];
        public readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Tokens = new(StringComparer.Ordinal);
        public bool Retired;
    }

    /// <summary>Registers an identity only after the durable store has authorized its use at this origin.</summary>
    public static void Trust(Uri origin, Guid instanceId, string identityKey)
    {
        if (!ClientApplicationAddressPolicy.IsValidHttpOrigin(origin) || instanceId == Guid.Empty ||
            !ServerIdentity.IsValidPublicKey(identityKey)) throw Mismatch();
        origin = RokatTransport.ClientApplicationOrigin(origin);
        lock (Gate)
        {
            // Re-loading disk pins while a transaction is in progress must not publish either route.
            if (PendingChanges.TryGetValue(origin, out var change))
            {
                if (Matches(change.Previous) || Matches(change.Candidate)) return;
                throw Mismatch();
            }
            var peer = new ServerIdentity(instanceId, identityKey);
            VerifyLocked(origin, peer, requireKnown: false);
            if (!Origins.ContainsKey(origin))
                Origins.Add(origin, new Scope(origin, peer));
            Keys[instanceId] = identityKey;
        }

        bool Matches(ServerTrustPin pin) => pin.InstanceId == instanceId && pin.IdentityKey == identityKey;
    }

    public static void TrustHistoricalIdentity(Uri retiredOrigin, Guid instanceId, string identityKey)
    {
        if (!ClientApplicationAddressPolicy.IsValidHttpOrigin(retiredOrigin) || instanceId == Guid.Empty ||
            !ServerIdentity.IsValidPublicKey(identityKey)) throw Mismatch();
        var origin = RokatTransport.ClientApplicationOrigin(retiredOrigin);
        lock (Gate)
        {
            if (Keys.TryGetValue(instanceId, out var saved) && saved != identityKey) throw Mismatch();
            Keys[instanceId] = identityKey;
            ChangedOrigins.Add(origin);
        }
    }

    /// <summary>Freezes the old origin, irreversibly retiring every authenticated pool before durable replacement.</summary>
    public static void BeginTrustChange(ServerTrustChange change)
    {
        var address = RokatTransport.ClientApplicationOrigin(change.Previous.Address);
        Scope[] retiring;
        lock (Gate)
        {
            if (!change.CanReplace || change.Candidate.Address != address || change.Previous.Address != address ||
                change.Previous.Retired || change.Candidate.Retired ||
                change.Previous.InstanceId == change.Candidate.InstanceId ||
                change.Previous.IdentityKey == change.Candidate.IdentityKey ||
                !ServerIdentity.IsValidPublicKey(change.Candidate.IdentityKey) ||
                change.Candidate.InstanceId == Guid.Empty ||
                PendingChanges.ContainsKey(address) || !Origins.TryGetValue(address, out var old) ||
                old.Retired || old.Identity.InstanceId != change.Previous.InstanceId ||
                old.Identity.PublicKey != change.Previous.IdentityKey || Keys.ContainsKey(change.Candidate.InstanceId))
                throw Mismatch();
            PendingChanges.Add(address, change);
            ChangedOrigins.Add(address);
            retiring = [old, .. Attempts.Where(scope => scope.Origin == address && !scope.Retired)];
            foreach (var scope in retiring) scope.Retired = true;
        }
        foreach (var scope in retiring) Retire(scope);
    }

    /// <summary>Publishes the exact replacement after the matching durable transaction has committed.</summary>
    public static void CompleteTrustChange(ServerTrustChange change)
    {
        lock (Gate)
        {
            if (!PendingChanges.TryGetValue(change.Previous.Address, out var pending) || pending != change ||
                Keys.TryGetValue(change.Candidate.InstanceId, out var knownKey) && knownKey != change.Candidate.IdentityKey)
                throw Mismatch();
            var peer = new ServerIdentity(change.Candidate.InstanceId, change.Candidate.IdentityKey);
            Origins[change.Candidate.Address] = new Scope(change.Candidate.Address, peer);
            Keys[peer.InstanceId] = peer.PublicKey;
            PendingChanges.Remove(change.Previous.Address);
        }
    }

    /// <summary>A failed durable transaction stays frozen; no old or uncommitted peer acquires authority.</summary>
    public static void AbortTrustChange(ServerTrustChange change)
    {
        lock (Gate)
            if (!PendingChanges.TryGetValue(change.Previous.Address, out var pending) || pending != change)
                throw Mismatch();
    }

    private static void Retire(Scope scope)
    {
        HttpMessageInvoker[] pools;
        lock (Gate)
        {
            pools = [.. scope.Pools];
            scope.Pools.Clear();
            scope.Aliases.Clear();
            scope.Tokens.Clear();
        }
        // Cancellation is requested immediately, but callbacks run asynchronously. In particular,
        // a callback may need the coordinator's store gate held by the replacement transaction.
        _ = CancelRetiredAsync(scope.Lifetime);
        foreach (var pool in pools) pool.Dispose();
    }

    private static async Task CancelRetiredAsync(CancellationTokenSource lifetime)
    {
        try { await lifetime.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException) { /* The scope is retired; no callback can reopen the old route. */ }
    }

    /// <summary>Bind a session token to the specific server identity that issued it. Local capabilities never go on the wire.</summary>
    public static bool IsLocalSessionCapability(string? token) => token?.StartsWith(AliasPrefix, StringComparison.Ordinal) == true;

    public static string BindSessionToken(Uri origin, Guid instanceId, string? identityKey, string rawToken)
    {
        // Reject server-issued strings in the reserved local-capability namespace on any route.
        if (IsLocalSessionCapability(rawToken)) throw Mismatch();
        if (!ClientApplicationAddressPolicy.IsValidHttpOrigin(origin)) return rawToken;
        origin = RokatTransport.ClientApplicationOrigin(origin);
        lock (Gate)
        {
            if (!ChangedOrigins.Contains(origin) || PendingChanges.ContainsKey(origin) ||
                !Origins.TryGetValue(origin, out var scope) || scope.Retired ||
                scope.Identity.InstanceId != instanceId || scope.Identity.PublicKey != identityKey)
                return rawToken;
            if (string.IsNullOrWhiteSpace(rawToken)) return rawToken;
            if (scope.Tokens.TryGetValue(rawToken, out var saved)) return saved;
            if (scope.Aliases.Count >= MaximumAliasesPerScope) throw Mismatch();
            string alias;
            do { alias = AliasPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)); }
            while (scope.Aliases.ContainsKey(alias));
            scope.Aliases.Add(alias, rawToken);
            scope.Tokens.Add(rawToken, alias);
            return alias;
        }
    }

    /// <summary>Captures a generation from an immutable expected identity, never merely the address at dispatch time.</summary>
    public static ServerRequestAuthority? CaptureAuthority(Uri origin, Guid expectedInstanceId)
    {
        origin = RokatTransport.ClientApplicationOrigin(origin);
        lock (Gate)
        {
            if (PendingChanges.ContainsKey(origin)) throw Mismatch();
            if (Origins.TryGetValue(origin, out var scope))
            {
                if (scope.Retired || scope.Identity.InstanceId != expectedInstanceId) throw Mismatch();
                return new ServerRequestAuthority(origin, expectedInstanceId, scope.Identity.PublicKey, scope.Generation);
            }

            // An already pinned instance can authenticate at a genuinely new origin only through
            // its isolated connection attempt; a pending authority never authorizes a replaced route.
            return Keys.TryGetValue(expectedInstanceId, out var key)
                ? new ServerRequestAuthority(origin, expectedInstanceId, key, Guid.Empty) : null;
        }
    }

    /// <summary>Capture before a delayed connection action may carry passwords or invitation codes.</summary>
    public static ServerRouteFence CaptureConnectionFence(Uri origin)
    {
        origin = RokatTransport.ClientApplicationOrigin(origin);
        lock (Gate)
        {
            // Snapshot even while a transition is pending. The eventual check rejects the
            // retired generation rather than raising an exception at the UI invocation boundary.
            Origins.TryGetValue(origin, out var scope);
            return new ServerRouteFence(origin, scope?.Generation, ChangedOrigins.Contains(origin));
        }
    }

    /// <summary>Permit stable first use, but reject a queued action from any previously observed route generation.</summary>
    public static void RequireConnectionFence(ServerRouteFence fence)
    {
        lock (Gate)
        {
            if (PendingChanges.ContainsKey(fence.Origin) || fence.Changed != ChangedOrigins.Contains(fence.Origin))
                throw Mismatch();
            Origins.TryGetValue(fence.Origin, out var scope);
            if (scope is { Retired: true } ||
                fence.Generation is { } generation && generation != scope?.Generation ||
                fence.Generation is null && fence.Changed)
                throw Mismatch();
        }
    }
    public static void SetRequestAuthority(HttpRequestMessage request, ServerRequestAuthority? authority)
    {
        if (authority is not null) request.Options.Set(RequestAuthority, authority);
    }

    private static void VerifyLocked(Uri origin, ServerIdentity peer, bool requireKnown, bool observeIdentityChange = false)
    {
        if (PendingChanges.ContainsKey(origin)) throw Mismatch();
        var known = Origins.TryGetValue(origin, out var scope);
        if (known && (scope!.Retired || scope.Identity != peer) || !known && requireKnown ||
            Keys.TryGetValue(peer.InstanceId, out var key) && key != peer.PublicKey)
        {
            // The callback runs after Noise verifies the signed identity transcript and before HTTP.
            if (observeIdentityChange && known && !scope!.Retired)
                throw new AppApiException(AppApiError.RequestFailed, "ServerIdentityMismatch")
                {
                    TrustChange = new ServerTrustChange(
                        ServerTrustPin.Create(origin, scope.Identity.InstanceId, scope.Identity.PublicKey),
                        ServerTrustPin.Create(origin, peer.InstanceId, peer.PublicKey))
                };
            throw Mismatch();
        }
    }

    private static void RequireUsableLocked(Scope scope, bool tentative)
    {
        if (scope.Retired || PendingChanges.ContainsKey(scope.Origin)) throw Mismatch();
        if (Origins.TryGetValue(scope.Origin, out var active))
        {
            if (active.Retired || (tentative ? active.Identity != scope.Identity : active != scope)) throw Mismatch();
        }
        else if (!tentative || !Keys.TryGetValue(scope.Identity.InstanceId, out var key) || key != scope.Identity.PublicKey)
            throw Mismatch();
    }

    private static void BindVerifiedStream(SocketsHttpHandler handler, Scope scope)
    {
        var verify = handler.PlaintextStreamFilter ?? throw new InvalidOperationException("Missing identity verification.");
        handler.PlaintextStreamFilter = async (connection, token) =>
        {
            var stream = await verify(connection, token).ConfigureAwait(false);
            // The callback above verifies the exact immutable peer before any HTTP bytes.
            // Scope retirement now also owns a possible upgraded WebSocket or response stream.
            return new ScopeBoundStream(stream, scope.Lifetime.Token);
        };
    }
    private static AppApiException Mismatch() => new(AppApiError.RequestFailed, "ServerIdentityMismatch");

    public static HttpMessageHandler CreateHandler(Uri? expectedOrigin = null) => new RoutedHandler(expectedOrigin);

    // Tests substitute only the socket connector. Noise, peer selection and trust checks remain real.
    internal static HttpMessageHandler CreateHandler(Uri? expectedOrigin,
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connectCallback) =>
        new RoutedHandler(expectedOrigin, connectCallback: connectCallback);

    public static HttpMessageHandler CreatePublicServerHandler(Uri expectedOrigin) =>
        new RoutedHandler(expectedOrigin, publicOnly: true);

    /// <summary>Isolates a new address of a trusted instance until its login commits the binding.</summary>
    public static HttpMessageHandler? CreateAttemptHandler(Uri origin, Guid instanceId, string identityKey)
    {
        if (!ClientApplicationAddressPolicy.IsValidHttpOrigin(origin)) throw Mismatch();
        origin = RokatTransport.ClientApplicationOrigin(origin);
        var expected = new ServerIdentity(instanceId, identityKey);
        lock (Gate)
        {
            if (!Keys.ContainsKey(instanceId)) throw Mismatch();
            VerifyLocked(origin, expected, requireKnown: false);
            if (Origins.ContainsKey(origin)) return null;
            var attempt = new Scope(origin, expected);
            Attempts.Add(attempt);
            return new RoutedHandler(origin, attempt);
        }
    }

    /// <summary>Only for credential-free probes. Unknown identities are observed without adding a durable binding.</summary>
    public static HttpMessageHandler CreatePreviewHandler(bool publicOnly = false,
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connectCallback = null) =>
        new CredentialFreePreviewHandler(publicOnly, connectCallback);

    private sealed class CredentialFreePreviewHandler(bool publicOnly,
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connectCallback) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _fresh = new(FreshPreviewPool(publicOnly, connectCallback));
        private readonly Dictionary<Scope, HttpMessageInvoker> _warmKnown = [];
        private readonly Dictionary<Uri, HttpMessageInvoker> _warmUnknown = [];
        private bool _disposed;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri is not { } uri ||
                request.Method != HttpMethod.Get && request.Method != HttpMethod.Head ||
                request.Headers.Contains("Authorization") || request.Headers.Contains("Cookie") ||
                request.Headers.Contains("Proxy-Authorization") || request.Content is not null || !IsPublicPreview(uri))
                throw Mismatch();

            var origin = RokatTransport.ClientApplicationOrigin(uri);
            Scope? scope = null;
            HttpMessageInvoker? discarded = null;
            HttpMessageInvoker pool;
            lock (Gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (PendingChanges.ContainsKey(origin)) throw Mismatch();

                // Cards and server info need the peer observation on this exact request.
                // Ping deliberately uses a warm connection, so latency excludes Noise negotiation.
                if (publicOnly || uri.AbsolutePath != ProtocolConstants.ServerPingPath &&
                    uri.AbsolutePath != ProtocolConstants.ServerIconPath &&
                    uri.AbsolutePath != ProtocolConstants.ServerBannerPath &&
                    uri.AbsolutePath != ProtocolConstants.ServerCoverPath)
                    pool = _fresh;
                else if (Origins.TryGetValue(origin, out scope))
                {
                    RequireUsableLocked(scope, tentative: false);
                    if (_warmUnknown.Remove(origin, out var previous)) discarded = previous;
                    foreach (var retired in _warmKnown.Keys.Where(item => item.Retired).ToArray())
                        _warmKnown.Remove(retired);
                    if (!_warmKnown.TryGetValue(scope, out pool!))
                    {
                        var fixedScope = scope;
                        pool = CreateWarmPool((address, peer) =>
                        {
                            lock (Gate)
                            {
                                RequireUsableLocked(fixedScope, tentative: false);
                                if (address != fixedScope.Origin || peer != fixedScope.Identity) throw Mismatch();
                            }
                        }, fixedScope);
                        _warmKnown.Add(scope, pool);
                        scope.Pools.Add(pool);
                    }
                }
                else if (!_warmUnknown.TryGetValue(origin, out pool!))
                {
                    // Before first pinning, public-only round trips can use a warm pool that
                    // remembers its first proven peer; once a pin exists this pool is not selected again.
                    if (_warmUnknown.Count >= 32)
                    {
                        var first = _warmUnknown.First();
                        _warmUnknown.Remove(first.Key);
                        discarded = first.Value;
                    }
                    ServerIdentity? observed = null;
                    pool = CreateWarmPool((address, peer) =>
                    {
                        lock (Gate)
                        {
                            if (address != origin || observed is not null && observed != peer)
                                throw Mismatch();
                            VerifyLocked(address, peer, requireKnown: false);
                            observed = peer;
                        }
                    });
                    _warmUnknown.Add(origin, pool);
                }
            }

            // Disposing a socket pool can race its identity callback; never hold Gate while doing so.
            discarded?.Dispose();
            if (scope is null) return await pool.SendAsync(request, token).ConfigureAwait(false);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, scope.Lifetime.Token);
            var response = await pool.SendAsync(request, linked.Token).ConfigureAwait(false);
            lock (Gate)
                if (!scope.Retired) return response;
            response.Dispose();
            throw Mismatch();
        }

        private HttpMessageInvoker CreateWarmPool(Action<Uri, ServerIdentity> verify, Scope? scope = null)
        {
            var handler = RokatHttp.CreateClientApplicationHandler(verify);
            handler.AutomaticDecompression = DecompressionMethods.All;
            if (connectCallback is not null) handler.ConnectCallback = connectCallback;
            if (scope is not null) BindVerifiedStream(handler, scope);
            return new HttpMessageInvoker(handler);
        }

        private static bool IsPublicPreview(Uri uri)
        {
            if (uri.AbsolutePath is ProtocolConstants.ServerInfoPath or ProtocolConstants.NetworkCardPath)
                return uri.Query.Length == 0;
            if (uri.AbsolutePath == ProtocolConstants.ServerPingPath)
                return uri.Query.StartsWith("?nonce=", StringComparison.Ordinal) &&
                       Guid.TryParseExact(uri.Query.AsSpan(7), "N", out _);
            if (uri.AbsolutePath is ProtocolConstants.ServerIconPath or ProtocolConstants.ServerBannerPath or ProtocolConstants.ServerCoverPath)
                return uri.Query.Length == 0 || uri.Query.StartsWith("?v=", StringComparison.Ordinal) &&
                    long.TryParse(uri.Query.AsSpan(3), System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out _);
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                HttpMessageInvoker[] pools;
                lock (Gate)
                {
                    _disposed = true;
                    pools = [.. _warmKnown.Values, .. _warmUnknown.Values];
                    foreach (var pair in _warmKnown) pair.Key.Pools.Remove(pair.Value);
                    _warmKnown.Clear();
                    _warmUnknown.Clear();
                }
                _fresh.Dispose();
                foreach (var pool in pools) pool.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private static SocketsHttpHandler FreshPreviewPool(bool publicOnly,
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connectCallback)
    {
        var handler = CreatePreviewPool(publicOnly, observeIdentityChange: false);
        handler.PooledConnectionLifetime = TimeSpan.Zero;
        handler.PooledConnectionIdleTimeout = TimeSpan.Zero;
        if (connectCallback is not null) handler.ConnectCallback = connectCallback;
        return handler;
    }
    private static bool HasQueryCredential(Uri uri)
    {
        foreach (var field in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = field.Split('=', 2)[0];
            if (Uri.UnescapeDataString(name).Equals("access_token", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static SocketsHttpHandler CreatePreviewPool(bool publicOnly, bool observeIdentityChange)
    {
        Action<Uri, ServerIdentity> verify = (origin, peer) =>
        {
            lock (Gate) VerifyLocked(origin, peer, requireKnown: false, observeIdentityChange);
        };
        var handler = publicOnly ? RokatHttp.CreateHandler(verify) : RokatHttp.CreateClientApplicationHandler(verify);
        handler.AutomaticDecompression = DecompressionMethods.All;
        return handler;
    }

    /// <summary>For official news, catalog and update services outside the Rokat application protocol.</summary>
    public static SocketsHttpHandler CreatePublicHandler()
    {
        var handler = RokatHttp.CreatePublicHandler();
        handler.AutomaticDecompression = DecompressionMethods.All;
        return handler;
    }

    /// <summary>Fresh anonymous discovery, and one immutable authenticated pool per authority generation.</summary>
    private sealed class RoutedHandler(Uri? expectedOrigin, Scope? pending = null, bool publicOnly = false,
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connectCallback = null) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _discovery = new(DiscoveryHandler(publicOnly, connectCallback, pending));
        private readonly Dictionary<Scope, HttpMessageInvoker> _authenticated = [];
        private bool _disposed;

        private static SocketsHttpHandler DiscoveryHandler(bool publicOnly,
            Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connectCallback, Scope? pending)
        {
            var handler = pending is null ? CreatePreviewPool(publicOnly, observeIdentityChange: !publicOnly)
                : RokatHttp.CreateClientApplicationHandler((origin, peer) =>
                {
                    lock (Gate)
                    {
                        RequireUsableLocked(pending, tentative: true);
                        if (origin != pending.Origin || peer != pending.Identity) throw Mismatch();
                    }
                });
            handler.AutomaticDecompression = DecompressionMethods.All;
            if (connectCallback is not null) handler.ConnectCallback = connectCallback;
            handler.PooledConnectionLifetime = TimeSpan.Zero;
            handler.PooledConnectionIdleTimeout = TimeSpan.Zero;
            if (pending is not null) BindVerifiedStream(handler, pending);
            return handler;
        }

        private HttpMessageInvoker PoolLocked(Scope scope)
        {
            foreach (var retired in _authenticated.Keys.Where(item => item.Retired).ToArray())
                _authenticated.Remove(retired);
            if (_authenticated.TryGetValue(scope, out var cached)) return cached;
            Action<Uri, ServerIdentity> verify = (origin, peer) =>
            {
                lock (Gate)
                {
                    RequireUsableLocked(scope, pending is not null);
                    if (scope.Origin != origin || scope.Identity != peer) throw Mismatch();
                }
            };
            var handler = publicOnly ? RokatHttp.CreateHandler(verify) : RokatHttp.CreateClientApplicationHandler(verify);
            handler.AutomaticDecompression = DecompressionMethods.All;
            if (connectCallback is not null) handler.ConnectCallback = connectCallback;
            BindVerifiedStream(handler, scope);
            var pool = new HttpMessageInvoker(handler);
            _authenticated.Add(scope, pool);
            scope.Pools.Add(pool);
            return pool;
        }

        private static bool IsAuthorizedLocked(HttpRequestMessage request, Scope scope, bool tentative,
            out string? wireToken)
        {
            wireToken = null;
            var changed = ChangedOrigins.Contains(scope.Origin);
            if (request.Options.TryGetValue(RequestAuthority, out var authority))
            {
                if (authority.Origin != scope.Origin || authority.InstanceId != scope.Identity.InstanceId ||
                    authority.IdentityKey != scope.Identity.PublicKey ||
                    authority.Generation != scope.Generation && !(tentative && !changed &&
                        (authority.Generation == Guid.Empty || Origins.TryGetValue(scope.Origin, out var active) &&
                            active.Generation == authority.Generation && active.Identity == scope.Identity)))
                    return false;
            }
            var authorization = request.Headers.Authorization;
            if (authorization is { Parameter: { } parameter } &&
                parameter.StartsWith(AliasPrefix, StringComparison.Ordinal))
            {
                // An alias can only be decoded by its own scope, never by the replacement or another origin.
                if (!authorization.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) ||
                    !scope.Aliases.TryGetValue(parameter, out wireToken)) return false;
            }
            else if (changed && request.Headers.Contains("Authorization")) return false;

            if (!changed) return true;
            // Query-only WebSocket credentials and legacy cookie credentials lack immutable provenance.
            // Reject them before sending, even if a body authority was accidentally attached.
            if (request.Headers.Contains("Cookie") || request.Headers.Contains("Proxy-Authorization") || HasQueryCredential(request.RequestUri!)) return false;
            return wireToken is not null || authority is not null;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri is not { } uri) throw Mismatch();
            var origin = RokatTransport.ClientApplicationOrigin(uri);
            if (expectedOrigin is not null && origin != RokatTransport.ClientApplicationOrigin(expectedOrigin)) throw Mismatch();
            // SignalR prefers HTTP/2 for negotiation. The verified Rokat stream needs HTTP/1.1
            // Upgrade before any request can be sent, including when a TLS proxy offers HTTP/2.
            if (request.Version > HttpVersion.Version11 && request.VersionPolicy == HttpVersionPolicy.RequestVersionOrLower)
            {
                request.Version = HttpVersion.Version11;
                request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
            }
            var discovery = request.Method == HttpMethod.Get && uri.AbsolutePath == ProtocolConstants.ServerInfoPath &&
                            uri.Query.Length == 0 && !request.Headers.Contains("Authorization") &&
                            !request.Headers.Contains("Cookie") && !request.Headers.Contains("Proxy-Authorization") && request.Content is null;
            try
            {
                if (discovery)
                {
                    lock (Gate)
                    {
                        ObjectDisposedException.ThrowIf(_disposed, this);
                        if (PendingChanges.ContainsKey(origin)) throw Mismatch();
                        if (pending is not null) RequireUsableLocked(pending, tentative: true);
                    }
                    var preview = await _discovery.SendAsync(request, token).ConfigureAwait(false);
                    if (RokatHttp.GetPeer(preview.RequestMessage) is not null) return preview;
                    preview.Dispose();
                    throw new AppApiException(AppApiError.RequestFailed, "SecureProtocolRequired");
                }

                string? wireToken;
                Scope scope;
                HttpMessageInvoker pool;
                lock (Gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    scope = pending ?? (Origins.TryGetValue(origin, out var active) ? active : throw Mismatch());
                    RequireUsableLocked(scope, pending is not null);
                    if (!IsAuthorizedLocked(request, scope, pending is not null, out wireToken)) throw Mismatch();
                    pool = PoolLocked(scope);
                }

                var originalAuthorization = request.Headers.Authorization;
                if (wireToken is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", wireToken);
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, scope.Lifetime.Token);
                    var response = await pool.SendAsync(request, linked.Token).ConfigureAwait(false);
                    lock (Gate)
                    {
                        if (!scope.Retired) return response;
                    }
                    response.Dispose();
                    throw Mismatch();
                }
                finally
                {
                    // Resilience pipelines reuse requests. Never let a decoded raw token survive an attempt.
                    if (wireToken is not null) request.Headers.Authorization = originalAuthorization;
                }
            }
            catch (HttpRequestException e)
            {
                for (Exception? cause = e; cause is not null; cause = cause.InnerException)
                {
                    if (cause is AppApiException failure) throw failure;
                    if (cause is RokatTransportException transport)
                        throw new AppApiException(AppApiError.RequestFailed, transport.Code);
                    if (cause is AuthenticationException)
                        throw new AppApiException(AppApiError.RequestFailed, "TlsCertificateInvalid");
                }
                throw;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                HttpMessageInvoker[] pools;
                lock (Gate)
                {
                    _disposed = true;
                    pools = [.. _authenticated.Values];
                    foreach (var pair in _authenticated) pair.Key.Pools.Remove(pair.Value);
                    _authenticated.Clear();
                    if (pending is not null) Attempts.Remove(pending);
                }
                _discovery.Dispose();
                foreach (var pool in pools) pool.Dispose();
                // The pending scope can still be observed by a concurrent retirement; its token source is GC-owned.
            }
            base.Dispose(disposing);
        }
    }
}
