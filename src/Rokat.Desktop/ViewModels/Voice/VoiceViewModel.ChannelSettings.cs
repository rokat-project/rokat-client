namespace Rokat.Desktop.ViewModels.Voice;

/// <summary>Exposes the connected room's shared settings independently of individual publication permissions.</summary>
public sealed partial class VoiceViewModel
{
    private Administration.ChannelSettingsViewModel CurrentChannelSettings { get; }

    private void RefreshCurrentChannelSettings()
    {
        var entry = _voiceContext;
        var context = entry?.Context;
        CurrentChannelSettings.ApplySnapshot(_media?.CurrentVoice is { IsAfk: false } && context is not null &&
                                             _serverChannels.TryGetValue((context.InstanceId, context.UserId),
                                                 out var channels)
            ? channels.FirstOrDefault(channel => channel.Id == CurrentVoiceChannelId)?.Settings
            : null);
    }
}
