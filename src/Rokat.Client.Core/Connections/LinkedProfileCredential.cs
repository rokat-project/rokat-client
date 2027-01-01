namespace Rokat.Client.Core.Connections;

/// <summary>Contains only identity material needed to attach a new device to an existing server profile.</summary>
public sealed record LinkedProfileCredential(Uri ServerAddress, Guid InstanceId, string DisplayName,
    string ProfileSecret, Guid UserId, string ProfileIdentityKey, string? ServerName,
    NetworkLinkIdentity? Network = null, string? ServerIdentityKey = null, string? FirstConnectionLinkCode = null)
{
    public override string ToString() =>
        $"{nameof(LinkedProfileCredential)} {{ InstanceId = {InstanceId:D}, UserId = {UserId:D} }}";
}
