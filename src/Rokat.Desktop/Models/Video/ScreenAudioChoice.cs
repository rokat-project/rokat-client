using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;
using Rokat.Media.Capture;

namespace Rokat.Desktop.Models.Video;

/// <summary>Names explicit safe audio choices and updates their labels with the desktop language.</summary>
public sealed class ScreenAudioChoice(string? sourceId, string? deviceName = null, string? screenId = null)
    : ObservableObject
{
    public string? SourceId { get; } = sourceId;

    internal bool IsForScreen(string? id)
    {
        return SourceId?.StartsWith("process:", StringComparison.Ordinal) != true ||
               (id is not null && StringComparer.Ordinal.Equals(screenId, id));
    }

    public TextValue DisplayName => SourceId is null ? TextValue.Resource("VideoAudioNone") :
        SourceId == SystemAudioSourcePolicy.ExcludeApplicationSource ? TextValue.Resource("VideoAudioExcludeRokat") :
        SourceId.StartsWith("process:", StringComparison.Ordinal) ? TextValue.Resource("VideoAudioWindowProcess") :
        TextValue.Format(TextValue.Resource("VideoAudioSeparateEndpoint"), deviceName);
}
