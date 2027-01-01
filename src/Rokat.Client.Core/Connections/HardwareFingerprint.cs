using System.Collections.ObjectModel;

namespace Rokat.Client.Core.Connections;

/// <summary>Represents one raw, untrusted hardware component captured on the client.</summary>
public sealed record HardwareComponent(HardwareComponentKind Kind, string? Value)
{
    public HardwareComponentKind Kind { get; } = Kind;
    public string? Value { get; } = Value;
}

/// <summary>Contains all values available for one client connection attempt.</summary>
public sealed record HardwareFingerprint
{
    public HardwareFingerprint(IEnumerable<HardwareComponent>? components)
        : this(HardwarePlatform.Windows, components)
    {
    }

    public HardwareFingerprint(HardwarePlatform platform, IEnumerable<HardwareComponent>? components)
    {
        Platform = platform;
        Components = new ReadOnlyCollection<HardwareComponent>(
            (List<HardwareComponent>)[.. (components ?? []).Where(component => component is not null)]);
    }

    public HardwareFingerprint(params HardwareComponent[] components)
        : this((IEnumerable<HardwareComponent>)components)
    {
    }

    public IReadOnlyList<HardwareComponent> Components { get; }
    private HardwarePlatform Platform { get; }

    /// <summary>Converts the platform abstraction to the bounded shared wire contract.</summary>
    public HardwareFingerprintDto ToContract()
    {
        var components = HardwareFingerprintPolicy.Normalize(Components.Select(component =>
            new HardwareComponentDto(component.Kind, component.Value ?? string.Empty)));
        return new HardwareFingerprintDto(Platform, components);
    }
}

/// <summary>Collects platform hardware values without coupling the client to Windows APIs.</summary>
public interface IHardwareFingerprintProvider
{
    Task<HardwareFingerprint> GetAsync(CancellationToken cancellationToken = default);
}
