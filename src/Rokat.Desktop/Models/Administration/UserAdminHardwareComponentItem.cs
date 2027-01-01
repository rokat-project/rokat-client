using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

public sealed record UserAdminHardwareComponentItem(HardwareComponentDto Value)
{
    public TextValue Name => TextValue.Resource(Value.Kind switch
    {
        HardwareComponentKind.CpuId => "UiProcessor",
        HardwareComponentKind.BiosUuid => "UserAdminBios",
        HardwareComponentKind.BaseboardSerial => "UserAdminMainboard",
        HardwareComponentKind.TpmId => "UserAdminTpm",
        HardwareComponentKind.PhysicalDiskSerial => "UserAdminDisk",
        HardwareComponentKind.MemorySerial => "UiMemory",
        _ => "UserAdminHardwareComponent"
    });

    public string Identifier => Value.Value;
}
