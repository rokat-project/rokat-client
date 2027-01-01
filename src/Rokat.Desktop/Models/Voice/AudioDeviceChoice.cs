using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Voice;

/// <summary>Labels audio endpoints consistently, including a stable distinction for duplicate friendly names.</summary>
public sealed record AudioDeviceChoice(string Id, TextValue DisplayName)
{
    public static AudioDeviceChoice SystemDevice(IEnumerable<Media.Capture.CaptureSource> sources)
    {
        var name = sources.FirstOrDefault(source => source.IsDefault)?.DisplayName;
        return new AudioDeviceChoice("default", string.IsNullOrWhiteSpace(name)
            ? TextValue.Resource("VoiceDefaultDevice")
            : TextValue.Resource("VoiceNamedSystemDevice", name));
    }

    public static IReadOnlyList<AudioDeviceChoice> FromSources(IEnumerable<Media.Capture.CaptureSource> sources)
    {
        var devices = sources.ToArray();
        var duplicates = devices.GroupBy(device => device.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (AudioDeviceChoice[])[.. devices.Select(device => new AudioDeviceChoice(device.Id, duplicates.Contains(device.DisplayName)
            ? $"{device.DisplayName} · {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(device.Id)))[..8]}"
            : device.DisplayName))];
    }
}
