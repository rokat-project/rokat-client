namespace Rokat.Client.Core.Connections;

/// <summary>Lifecycle state of one server context.</summary>
public enum ServerContextState
{
    New,
    Checking,
    PasswordRequired,
    Connected,
    Disconnected,
    Failed
}
