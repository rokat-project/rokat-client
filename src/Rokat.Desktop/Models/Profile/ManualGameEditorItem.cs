using CommunityToolkit.Mvvm.ComponentModel;

namespace Rokat.Desktop.Models.Profile;

/// <summary>Presents one explicitly registered local game and its optional trusted launch address.</summary>
public sealed partial class ManualGameEditorItem : ObservableObject
{
    public required string ExecutableName { get; init; }
    [ObservableProperty] public partial string Name { get; set; } = string.Empty;
    [ObservableProperty] public partial string LaunchUri { get; set; } = string.Empty;
}
