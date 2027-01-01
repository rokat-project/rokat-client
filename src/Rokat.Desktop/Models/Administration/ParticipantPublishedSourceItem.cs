using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Provides a readable label for one source published by a voice participant.</summary>
public sealed record ParticipantPublishedSourceItem(string Value)
{
    public TextValue Name => TextValue.Resource(Value switch
    {
        "camera" => "UiCamera",
        "screen_share" => "UiScreenSharing",
        "microphone" => "UiMicrophone",
        "screen_share_audio" => "UserAdminVoiceSourceScreenAudio",
        _ => "UserAdminVoiceSourceOther"
    });
}
