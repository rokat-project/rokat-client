using Rokat.Contracts;

namespace Rokat.Client.Transport.Http;

/// <summary>Changes the text channel that publishes activity to the server news feed.</summary>
public sealed partial class HttpAppApi
{
    public Task<ChannelAnnouncementResultDto> SetChannelAnnouncementAsync(Uri serverAddress, string accessToken,
        Guid channelId, ChannelAnnouncementSettingsDto request, CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.SetChannelAnnouncementAsync(channelId, request, ct), cancellationToken);
}
