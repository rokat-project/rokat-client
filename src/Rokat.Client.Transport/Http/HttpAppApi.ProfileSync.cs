namespace Rokat.Client.Transport.Http;

/// <summary>Reads and updates profile-wide read state and per-device notification routing.</summary>
public sealed partial class HttpAppApi
{
    public Task<IReadOnlyList<ProfileReadPositionDto>> GetProfileReadPositionsAsync(Uri serverAddress,
        string accessToken, CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, token) => client.GetProfileReadPositionsAsync(token), cancellationToken,
            MaximumTextHistoryResponseBytes);

    public Task<ProfileReadPositionDto> UpdateProfileReadPositionAsync(Uri serverAddress, string accessToken,
        UpdateProfileReadPositionRequest request, CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, token) => client.UpdateProfileReadPositionAsync(request, token), cancellationToken);

    public Task<IReadOnlyList<ProfileChannelPreferenceDto>> GetProfileChannelPreferencesAsync(Uri serverAddress,
        string accessToken, CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, token) => client.GetProfileChannelPreferencesAsync(token), cancellationToken,
            MaximumTextHistoryResponseBytes);

    public Task<ProfileChannelPreferenceDto> UpdateProfileChannelPreferenceAsync(Uri serverAddress,
        string accessToken, UpdateProfileChannelPreferenceRequest request,
        CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, token) => client.UpdateProfileChannelPreferenceAsync(request, token), cancellationToken);

    public Task<DeviceNotificationMode> UpdateDeviceNotificationModeAsync(Uri serverAddress, string accessToken,
        UpdateDeviceNotificationModeRequest request, CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, token) => client.UpdateDeviceNotificationModeAsync(request, token), cancellationToken);

    public Task<DeviceListResponse> GetDevicesAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, token) => client.GetApiV1DevicesAsync(token), cancellationToken);

    public Task RenameDeviceAsync(Uri serverAddress, string accessToken, Guid deviceId, RenameDeviceRequest request,
        CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, token) => client.PatchApiV1DevicesDeviceIdAsync(deviceId, request, token), cancellationToken);

    public Task DisconnectDeviceAsync(Uri serverAddress, string accessToken, Guid deviceId,
        CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, token) => client.DeleteApiV1DevicesDeviceIdAsync(deviceId, token), cancellationToken);

    public Task DisconnectOtherDevicesAsync(Uri serverAddress, string accessToken,
        CancellationToken cancellationToken = default) =>
        InvokeAuthenticatedAsync(serverAddress, accessToken,
            (client, token) => client.DeleteApiV1DevicesOthersAsync(token), cancellationToken);
}
