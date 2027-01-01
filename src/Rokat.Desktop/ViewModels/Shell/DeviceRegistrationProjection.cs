using Rokat.Client.Application.Network;
using Rokat.Client.Core.Connections;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Projects registrations on other servers for the selected installation.</summary>
internal sealed class DeviceRegistrationProjection
{
    private IReadOnlyList<NetworkRegistration> _registrations = [];

    public bool Update(IReadOnlyList<NetworkRegistration> registrations)
    {
        if (_registrations.SequenceEqual(registrations)) return false;
        _registrations = registrations;
        return true;
    }

    public string? Describe(Guid instanceId, Guid deviceId, IEnumerable<ServerContextEntry> contexts)
    {
        var registration = _registrations.FirstOrDefault(entry =>
            entry.InstanceId == instanceId && entry.DeviceId == deviceId);
        if (registration is null || registration.InstallationId == Guid.Empty) return null;
        var names = (from other in _registrations
                     where other.InstallationId == registration.InstallationId && other.InstanceId != instanceId
                     join connected in contexts on other.InstanceId equals connected.InstanceId
                     select connected.ServerName + " · " + other.Name).Distinct().Order().ToArray();
        return names.Length == 0 ? null : string.Format(Strings.Get("DevicesAlsoRegistered"), string.Join(", ", names));
    }
}
