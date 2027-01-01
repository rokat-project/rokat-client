using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Administration;

/// <summary>Formats one participant device and its connection state for the technical information panel.</summary>
public sealed record UserAdminDeviceItem(ProfileDeviceDto Value)
{
    public string Name => Value.Platform + " · " + Value.Id.ToString("N")[..8];
    public TextValue FirstSeen => TextValue.Resource("UserAdminFirstSeen", Value.FirstSeenAt.ToLocalTime());
    public TextValue LastSeen => TextValue.Resource("UserAdminLastSeen", Value.LastSeenAt.ToLocalTime());
    public TextValue State => TextValue.Resource(Value.IsBlocked ? "UserAdminDeviceBlocked" : "UserAdminDeviceAllowed");
    public TextValue ConnectionState => TextValue.Resource(Value.IsConnected
        ? "UserAdminDeviceConnected"
        : "UserAdminDeviceDisconnected");

    public IReadOnlyList<UserAdminHardwareComponentItem> Components =>
        (UserAdminHardwareComponentItem[])[.. Value.Components.Select(value => new UserAdminHardwareComponentItem(value))];
}
