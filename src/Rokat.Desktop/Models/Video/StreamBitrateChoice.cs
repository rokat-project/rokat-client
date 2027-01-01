using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Video;

public sealed record StreamBitrateChoice(int BitrateKbps)
{
    public TextValue Name =>
        BitrateKbps == 0 ? TextValue.Resource("UiAuto") :
            TextValue.Resource("ScreenBitrateValue", BitrateKbps / 1000d);
}
