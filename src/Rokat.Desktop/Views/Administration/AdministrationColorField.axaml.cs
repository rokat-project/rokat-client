using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Interactivity;
using Rokat.Desktop.Models.Profile;

namespace Rokat.Desktop.Views.Administration;

/// <summary>Edits one server color through preset swatches, the standard color picker or a hexadecimal value.</summary>
public sealed partial class AdministrationColorField : UserControl
{
    public static readonly StyledProperty<string> ValueProperty =
        AvaloniaProperty.Register<AdministrationColorField, string>(nameof(Value), string.Empty,
            defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<string> LabelProperty =
        AvaloniaProperty.Register<AdministrationColorField, string>(nameof(Label), string.Empty);

    public static readonly StyledProperty<ICommand?> ResetCommandProperty =
        AvaloniaProperty.Register<AdministrationColorField, ICommand?>(nameof(ResetCommand));

    public AdministrationColorField() => InitializeComponent();

    public ICommand? ResetCommand
    {
        get => GetValue(ResetCommandProperty);
        set => SetValue(ResetCommandProperty, value);
    }

    public string Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public string Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public IReadOnlyList<ProfileAccentChoice> Choices { get; } =
    [
        new("#5865F2", "AdminSwatchIndigo"), new("#8967C9", "ProfileColorPurple"),
        new("#BD5382", "ProfileColorPink"), new("#C86C49", "AdminSwatchTerracotta"),
        new("#C68C28", "ProfileColorOrange"), new("#279781", "ProfileColorGreen"),
        new("#3985C4", "ProfileColorBlue"), new("#797D88", "AdminSwatchGray")
    ];

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ValueProperty) return;
        foreach (var choice in Choices)
            choice.IsSelected = string.Equals(choice.Color, Value?.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private void SelectColor(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: ProfileAccentChoice choice }) SetCurrentValue(ValueProperty, choice.Color);
    }
}
