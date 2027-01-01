using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace Rokat.Desktop.Infrastructure.Presentation;

/// <summary>Restores scrolling for keyboard and programmatic focus when the viewer's automatic focus scrolling is disabled.</summary>
public sealed class ScrollFocus : AvaloniaObject
{
    public static readonly AttachedProperty<bool> BringIntoViewOnNonPointerFocusProperty =
        AvaloniaProperty.RegisterAttached<ScrollFocus, ScrollViewer, bool>("BringIntoViewOnNonPointerFocus");

    static ScrollFocus()
    {
        BringIntoViewOnNonPointerFocusProperty.Changed.AddClassHandler<ScrollViewer>((viewer, change) =>
        {
            if (change.GetNewValue<bool>())
                viewer.GotFocus += OnGotFocus;
            else
                viewer.GotFocus -= OnGotFocus;
        });
    }

    private ScrollFocus()
    {
    }

    public static bool GetBringIntoViewOnNonPointerFocus(ScrollViewer viewer) =>
        viewer.GetValue(BringIntoViewOnNonPointerFocusProperty);

    public static void SetBringIntoViewOnNonPointerFocus(ScrollViewer viewer, bool value) =>
        viewer.SetValue(BringIntoViewOnNonPointerFocusProperty, value);

    private static void OnGotFocus(object? sender, FocusChangedEventArgs args)
    {
        if (args.NavigationMethod != NavigationMethod.Pointer &&
            args.Source is Control target && !ReferenceEquals(target, sender))
            target.BringIntoView();
    }
}
