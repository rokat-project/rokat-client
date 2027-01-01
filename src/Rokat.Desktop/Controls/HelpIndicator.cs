using Avalonia.Controls;
using Avalonia.Input;

namespace Rokat.Desktop.Controls;

/// <summary>Displays native hover help without a button and makes the same text available to keyboard users.</summary>
public sealed class HelpIndicator : Border
{
    public HelpIndicator()
    {
        // Keep the current field and selection even if the pointer is pressed over the hint.
        GettingFocus += (_, e) =>
        {
            if (e.NavigationMethod == NavigationMethod.Pointer) e.TryCancel();
        };
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        if (e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional)
            ToolTip.SetIsOpen(this, true);
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        if (ToolTip.GetIsOpen(this)) ToolTip.SetIsOpen(this, false);
        base.OnLostFocus(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && ToolTip.GetIsOpen(this))
        {
            ToolTip.SetIsOpen(this, false);
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }
}
