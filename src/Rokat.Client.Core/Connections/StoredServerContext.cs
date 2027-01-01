namespace Rokat.Client.Core.Connections;

/// <summary>Stores one server profile and its current session key.</summary>
public sealed record StoredServerContext(
    Uri ServerAddress,
    Guid InstanceId,
    string DisplayName,
    string? ProfileSecret,
    StoredSessionCredential? Session,
    Guid UserId = default,
    bool AutoConnect = true,
    string? ServerName = null,
    string? PendingConnectionLinkCode = null,
    bool Hidden = false,
    bool SetupRequired = false,
    Guid DeviceId = default,
    string? DeviceSecret = null,
    string? ProfileIdentityKey = null,
    string? ServerIdentityKey = null,
    string? FirstConnectionLinkCode = null)
{
    public override string ToString() =>
        $"{nameof(StoredServerContext)} {{ InstanceId = {InstanceId:D}, UserId = {UserId:D}, DeviceId = {DeviceId:D}, HasProfileSecret = {ProfileSecret is not null} }}";

    internal StoredServerContext AsHidden() => this with { Session = null, AutoConnect = false, Hidden = true };

    internal bool IsRetired(IReadOnlyList<ServerTrustPin> pins) =>
        Hidden && Session is null && !AutoConnect &&
        pins.Any(pin => pin.Retired && pin.Address == ServerAddress &&
                        pin.InstanceId == InstanceId && pin.IdentityKey == ServerIdentityKey);
}
