using Rokat.Client.Core.Transport;

namespace Rokat.Client.Core.Connections;

/// <summary>Runtime state for one server instance and its user session.</summary>
public sealed class ServerContext
{
    private StoredSessionCredential? _restoredCredential;

    public ServerContext(Uri serverAddress, Guid instanceId, string displayName, string? profileSecret,
        SessionTokenResponse? session = null, ServerContextState state = ServerContextState.New, Guid userId = default,
        bool autoConnect = true, string? serverName = null, StoredSessionCredential? restoredCredential = null,
        string? pendingConnectionLinkCode = null, bool hidden = false, bool setupRequired = false,
        Guid deviceId = default, string? deviceSecret = null, string? profileIdentityKey = null,
        string? serverIdentityKey = null, string? firstConnectionLinkCode = null)
    {
        if (!Enum.IsDefined(state)) throw new ArgumentOutOfRangeException(nameof(state));
        if (session is not null) ValidateSession(session);
        if (state == ServerContextState.Connected && session is null)
            throw new ArgumentException("A connected context requires a confirmed session.", nameof(session));
        ServerAddress = NormalizeAddress(serverAddress);
        InstanceId = instanceId;
        ServerIdentityKey = serverIdentityKey;
        FirstConnectionLinkCode = firstConnectionLinkCode;
        DisplayName = string.IsNullOrWhiteSpace(displayName) ? "Сервер" : displayName.Trim();
        ProfileSecret = profileSecret;
        Session = session;
        _restoredCredential = restoredCredential;
        PendingConnectionLinkCode = pendingConnectionLinkCode;
        Hidden = hidden;
        SetupRequired = setupRequired;
        DeviceId = deviceId == Guid.Empty ? Guid.NewGuid() : deviceId;
        DeviceSecret = string.IsNullOrWhiteSpace(deviceSecret)
            ? Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))
            : deviceSecret;
        if (!string.IsNullOrWhiteSpace(profileIdentityKey)) ProfileIdentityKey = profileIdentityKey;
        else
        {
            using var identity = System.Security.Cryptography.ECDsa.Create(
                System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
            ProfileIdentityKey = Convert.ToBase64String(identity.ExportPkcs8PrivateKey());
        }
        State = session is not null && state == ServerContextState.New ? ServerContextState.Connected : state;
        UserId = userId;
        AutoConnect = autoConnect;
        ServerName = string.IsNullOrWhiteSpace(serverName) ? ServerAddress.Host : serverName.Trim();
    }

    public Uri ServerAddress { get; }
    public Guid InstanceId { get; }
    public string? ServerIdentityKey { get; }
    public string? FirstConnectionLinkCode { get; }
    public Guid UserId { get; }

    /// <summary>Indicates that this connection established the first saved profile for the server.</summary>
    public bool IsFirstConnection { get; internal init; }

    public bool AutoConnect { get; private set; }
    public bool Hidden { get; private set; }
    public bool SetupRequired { get; private set; }
    public string ServerName { get; private set; }
    public ServerInfoResponse? ServerInfo { get; private set; }
    public string DisplayName { get; private set; }
    public string? ProfileSecret { get; }
    public SessionTokenResponse? Session { get; private set; }
    public ServerContextState State { get; private set; }
    /// <summary>Returns the transport capability for this immutable server identity; the durable session stays raw.</summary>
    public string? SessionToken => Session is { } session ? BindSessionToken(session.SessionToken) : null;

    internal string BindSessionToken(string rawToken) =>
        ServerHttpTransport.BindSessionToken(ServerAddress, InstanceId, ServerIdentityKey, rawToken);
    public string? PendingConnectionLinkCode { get; }
    public Guid DeviceId { get; }
    public string DeviceSecret { get; }
    public string ProfileIdentityKey { get; }

    public void ObserveRelease(ServerInfoResponse info)
    {
        if (info.InstanceId != InstanceId) return;
        ServerInfo = info;
    }


    internal void FailConnection(bool passwordRequired = false)
    {
        State = passwordRequired ? ServerContextState.PasswordRequired : ServerContextState.Failed;
    }

    internal void AcceptSession(SessionTokenResponse session)
    {
        ValidateSession(session);
        Session = session;
        _restoredCredential = null;
        State = ServerContextState.Connected;
    }

    internal void Disconnect()
    {
        Session = null;
        ServerInfo = null;
        _restoredCredential = null;
        State = ServerContextState.Disconnected;
    }

    private static void ValidateSession(SessionTokenResponse session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(session.SessionToken) || ServerHttpTransport.IsLocalSessionCapability(session.SessionToken))
            throw new ArgumentException("A confirmed session requires a session credential.",
                nameof(session));
    }

    internal void SetAutoConnect(bool autoConnect)
    {
        AutoConnect = autoConnect;
    }

    internal void SetHidden(bool hidden)
    {
        Hidden = hidden;
    }

    internal void SetServerName(string serverName)
    {
        ServerName = serverName;
    }

    internal void SetDisplayName(string displayName) => DisplayName = displayName;

    internal void SetSetupRequired(bool setupRequired)
    {
        SetupRequired = setupRequired;
    }

    /// <summary>Restores the same identity and first-login source for all offline and projected entries.</summary>
    internal static ServerContext FromStored(StoredServerContext stored,
        ServerContextState state = ServerContextState.Disconnected) =>
        new(stored.ServerAddress, stored.InstanceId, stored.DisplayName, stored.ProfileSecret, null, state,
            stored.UserId, stored.AutoConnect, stored.ServerName, stored.Session, stored.PendingConnectionLinkCode,
            stored.Hidden, stored.SetupRequired, stored.DeviceId, stored.DeviceSecret, stored.ProfileIdentityKey,
            stored.ServerIdentityKey, stored.FirstConnectionLinkCode);

    internal StoredServerContext ToStored()
    {
        return new StoredServerContext(ServerAddress, InstanceId, DisplayName, ProfileSecret,
            StoredSessionCredential.FromSession(Session) ?? _restoredCredential, UserId, AutoConnect, ServerName,
            PendingConnectionLinkCode, Hidden, SetupRequired, DeviceId, DeviceSecret, ProfileIdentityKey, ServerIdentityKey,
            FirstConnectionLinkCode);
    }

    /// <summary>Validates and canonicalizes a server API root address.</summary>
    public static Uri NormalizeAddress(Uri address)
    {
        ValidateAddress(address);

        return Rokat.Contracts.Transport.RokatTransport.ClientApplicationOrigin(address);
    }

    internal static void ValidateAddress(Uri address)
    {
        if (!ClientApplicationAddressPolicy.IsValidHttpOrigin(address))
            throw new ArgumentException("The server address is invalid.", nameof(address));
    }
}
