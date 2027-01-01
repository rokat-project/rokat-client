using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Transports bounded AFK state over the authenticated application API.</summary>
public sealed partial class HttpAppApi : IAfkApi
{
    public async Task<AfkStateResponse> GetAfkStateAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default)
    {
        return ValidateAfk(await InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, ct) => client.GetApiV1AfkAsync(ct), cancellationToken).ConfigureAwait(false));
    }

    public async Task<AfkStateResponse> EnterAfkAsync(Uri serverAddress, string accessToken, EnterAfkRequest request,
        CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(accessToken);
        ArgumentNullException.ThrowIfNull(request);
        ValidateVoiceIds(request.RequestId, request.ChannelId);
        var state = ValidateAfk(await InvokeGeneratedAsync(serverAddress, accessToken,
            (client, ct) => client.PostApiV1AfkEnterAsync(request, ct), cancellationToken).ConfigureAwait(false));
        return state.Placement?.ChannelId != request.ChannelId
            ? throw new AppApiException(AppApiError.InvalidResponse)
            : state;
    }

    private static AfkStateResponse ValidateAfk(AfkStateResponse state)
    {
        if (state.Settings is not { Version: > 0, TimeoutMinutes: > 0, Name.Length: > 0 and <= 128 } ||
            state.Settings.ChannelId == Guid.Empty || (state.Placement is { } placement &&
                                                       (placement.SessionId == Guid.Empty ||
                                                        placement.ChannelId != state.Settings.ChannelId ||
                                                        string.IsNullOrWhiteSpace(placement.Name))))
            throw new AppApiException(AppApiError.InvalidResponse);
        return state;
    }
}
