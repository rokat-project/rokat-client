using CommunityToolkit.Mvvm.ComponentModel;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.ViewModels.Shell;

/// <summary>Projects a compact network value and its quality independently of localization and theme colors.</summary>
public sealed partial class NetworkMetricViewModel : ObservableObject
{
    [ObservableProperty] public partial TextValue ValueText { get; private set; } = "—";

    [ObservableProperty] public partial bool HasValue { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGood), nameof(IsFair), nameof(IsPoor))]
    private partial int Quality { get; set; }

    public bool IsGood => Quality == 1;
    public bool IsFair => Quality == 2;
    public bool IsPoor => Quality == 3;

    internal void Set(double? value, bool speed, int quality)
    {
        var valid = value is { } number && double.IsFinite(number) && number >= 0;
        ValueText = valid ? TextValue.Number(Math.Min(value!.Value, speed ? 999.9 : 999), speed ? "0.0" : "0") : "—";
        Quality = valid ? quality : 0;
        HasValue = valid;
    }
}
