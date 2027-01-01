using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Servers;

/// <summary>Maps setup validation fields to their wizard steps and localized messages.</summary>
internal static class ServerSetupValidation
{
    public static string Message(string field, bool hasServerName)
    {
        var resource = field switch
        {
            "name" => hasServerName ? "AdminGeneralNameInvalid" : "UiServerNameRequired",
            "iconcrop" => "ServerSetupIconCropInvalid",
            "bannercrop" => "ServerSetupBannerCropInvalid",
            "channels.name" => "ServerSetupChannelNameRequired",
            "channels" => "ServerSetupChannelRequired",
            "password.required" => "ServerSetupPasswordRequired",
            _ => "ServerSetupPasswordLength"
        };
        var message = resource == "AdminGeneralNameInvalid"
            ? string.Format(Strings.Culture, Strings.Get(resource), ServerAppearanceLimits.NameLength)
            : Strings.Get(resource);
        return message;
    }

    public static ServerSetupStep StepForField(string field) => field switch
    {
        "name" or "iconcrop" or "bannercrop" => ServerSetupStep.Appearance,
        "channels" or "channels.name" => ServerSetupStep.Channels,
        _ => ServerSetupStep.Access
    };

}
