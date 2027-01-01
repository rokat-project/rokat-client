using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Models.Profile;

/// <summary>Tracks the selection and tooltip of a profile accent swatch.</summary>
public sealed partial class ProfileAccentChoice(string color, string labelKey) : ObservableObject
{
    public string Color { get; } = color;
    public TextValue Label { get; } = TextValue.Resource(labelKey);
    [ObservableProperty] public partial bool IsSelected { get; set; }
}
