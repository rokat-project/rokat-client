namespace Rokat.Client.Core.Transport;

/// <summary>Owns the private channel used for authentication, cleanup or recovery at an uncommitted address.</summary>
public interface IServerConnectionAttempt : IDisposable
{
    IAppApi App { get; }
    INetworkApi Network { get; }
}
