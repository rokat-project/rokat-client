using Rokat.Client.Core.Transport;

namespace Rokat.Client.Transport.Http;

/// <summary>Reads and updates versioned voice capacity through authenticated channel-management endpoints.</summary>
public sealed partial class HttpAppApi
{
    public async Task<VoiceChannelSettingsDto> GetVoiceChannelSettingsAsync(Uri server, string token, Guid channelId,
        CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(token);
        if (channelId == Guid.Empty) throw new ArgumentException("Voice channel is required.", nameof(channelId));
        var settings = await InvokeGeneratedAsync(server, token,
                (client, ct) => client.GetApiV1ChannelsChannelIdGuidVoiceSettingsAsync(channelId, ct),
                cancellationToken)
            .ConfigureAwait(false);
        ValidateVoiceSettings(settings, channelId);
        return settings;
    }

    public async Task<VoiceChannelSettingsDto> UpdateVoiceChannelSettingsAsync(Uri server, string token, Guid channelId,
        UpdateVoiceChannelSettingsRequest request, CancellationToken cancellationToken = default)
    {
        ValidateAccessToken(token);
        ArgumentNullException.ThrowIfNull(request);
        ValidateVoiceIds(request.RequestId, channelId);
        if (request.MaxParticipants is <= 0 || request.ExpectedVersion < 1 ||
            !MediaQualityPolicy.IsMicrophoneBitrate(request.MicrophoneBitrateKbps))
            throw new ArgumentException("Voice settings are invalid.", nameof(request));
        var settings = await InvokeGeneratedAsync(server, token,
                (client, ct) => client.PutApiV1ChannelsChannelIdGuidVoiceSettingsAsync(channelId, request, ct),
                cancellationToken)
            .ConfigureAwait(false);
        ValidateVoiceSettings(settings, channelId);
        return settings;
    }

    private static void ValidateVoiceSettings(VoiceChannelSettingsDto settings, Guid channelId)
    {
        if (settings.ChannelId != channelId || settings.MaxParticipants is <= 0 || settings.Version < 1 ||
            !MediaQualityPolicy.IsMicrophoneBitrate(settings.MicrophoneBitrateKbps) ||
            !MediaQualityPolicy.IsMicrophoneBitrate(settings.MaximumMicrophoneBitrateKbps) ||
            settings.EffectiveMicrophoneBitrateKbps != MediaQualityPolicy.EffectiveMicrophoneBitrate(
                settings.MicrophoneBitrateKbps, settings.MaximumMicrophoneBitrateKbps))
            throw new AppApiException(AppApiError.InvalidResponse);
    }
}
