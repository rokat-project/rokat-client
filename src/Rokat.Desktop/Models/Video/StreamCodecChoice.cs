using Rokat.Desktop.Localization;
using Rokat.Media;

namespace Rokat.Desktop.Models.Video;

/// <summary>Automatic selection resolves to the same concrete encoder choice as an explicit codec.</summary>
public sealed record StreamCodecChoice(MediaVideoCodec Codec, bool HasHardware, bool IsAutomatic = false,
    bool IsCpuForced = false)
{
    public string CodecName => Codec == MediaVideoCodec.H264 ? "H.264" : "AV1";
    public TextValue Name => IsAutomatic ? TextValue.Resource("ScreenCodingAutoCodec", CodecName) : CodecName;
    public TextValue HardwareHint => TextValue.Resource(IsCpuForced ? "VideoStreamCpuForced" :
        HasHardware ? "VideoStreamHardwareAvailable" : "VideoStreamHardwareUnavailable");
}
