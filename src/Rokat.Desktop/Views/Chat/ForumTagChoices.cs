using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Supplies a typed command to forum tag item templates while retaining the standard items control styling.</summary>
public sealed class ForumTagChoices : ItemsControl
{
    public static readonly StyledProperty<ICommand?> ItemCommandProperty =
        AvaloniaProperty.Register<ForumTagChoices, ICommand?>(nameof(ItemCommand));

    public ICommand? ItemCommand
    {
        get => GetValue(ItemCommandProperty);
        set => SetValue(ItemCommandProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(ItemsControl);
}
