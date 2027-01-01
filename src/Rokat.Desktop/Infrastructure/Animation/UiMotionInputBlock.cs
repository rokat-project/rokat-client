using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace Rokat.Desktop.Infrastructure.Animation;

/// <summary>Suspends pointer and keyboard focus during an exit without changing disabled colors or command availability.</summary>
internal sealed class UiMotionInputBlock : IDisposable
{
    private readonly List<IDisposable?> _overrides = [];

    public UiMotionInputBlock(Control control)
    {
        _overrides.Add(control.SetValue(InputElement.IsHitTestVisibleProperty, false, BindingPriority.Animation));
        _overrides.Add(control.SetValue(KeyboardNavigation.TabNavigationProperty, KeyboardNavigationMode.None,
            BindingPriority.Animation));

        // Clear an existing edit focus as well as excluding this subtree from subsequent navigation.
        var focusManager = TopLevel.GetTopLevel(control)?.FocusManager;
        if (focusManager?.GetFocusedElement() is Avalonia.Visual focused &&
            (ReferenceEquals(control, focused) || control.IsVisualAncestorOf(focused)))
            focusManager.Focus(null);

        foreach (var element in control.GetVisualDescendants().OfType<InputElement>().Prepend(control))
            if (element.Focusable)
                _overrides.Add(element.SetValue(InputElement.FocusableProperty, false, BindingPriority.Animation));
    }

    public void Dispose()
    {
        // Property overrides restore the latest binding/style value, rather than a saved boolean.
        for (var index = _overrides.Count - 1; index >= 0; index--) _overrides[index]?.Dispose();
        _overrides.Clear();
    }
}
