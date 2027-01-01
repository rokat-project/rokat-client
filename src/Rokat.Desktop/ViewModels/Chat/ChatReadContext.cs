using Rokat.Client.Core.Connections;

namespace Rokat.Desktop.ViewModels.Chat;

/// <summary>Keeps cache identity fixed for one chat while credentials and channel selection can change.</summary>
internal sealed class ChatReadContext(ServerContext server, Func<string> accessToken,
    Func<CancellationToken> selection, CancellationToken lifetime)
{
    public Uri Address { get; } = server.ServerAddress;
    public Guid InstanceId { get; } = server.InstanceId;
    public Guid UserId { get; } = server.UserId;
    public CancellationToken Lifetime { get; } = lifetime;
    public string AccessToken => accessToken();
    public CancellationToken Selection => selection();
}
