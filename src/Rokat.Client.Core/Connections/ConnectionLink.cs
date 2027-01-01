namespace Rokat.Client.Core.Connections;

public sealed record ConnectionLink(
    Uri ServerAddress,
    string? DisplayName,
    string? ReferenceCode = null)
{
    public override string ToString() => nameof(ConnectionLink);
}
