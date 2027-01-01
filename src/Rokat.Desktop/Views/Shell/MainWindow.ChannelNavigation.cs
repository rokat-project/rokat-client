using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Rokat.Desktop.ViewModels.Shell;

namespace Rokat.Desktop.Views.Shell;

/// <summary>Continues keyboard traversal when the next channel row is outside the realized viewport.</summary>
public sealed partial class MainWindow
{
    private void OnChannelRowGotFocus(object? sender, FocusChangedEventArgs args)
    {
        if (sender is not Button row || args.NavigationMethod is not (NavigationMethod.Tab or NavigationMethod.Directional))
            return;
        var label = row.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(text => text.Classes.Contains("channelNavigationName"));
        if (label?.TextLayout.TextLines.Any(line => line.HasCollapsed) == true)
            ToolTip.SetIsOpen(row, true);
    }

    private void OnChannelRowLostFocus(object? sender, FocusChangedEventArgs _)
    {
        if (sender is Button row && ToolTip.GetIsOpen(row)) ToolTip.SetIsOpen(row, false);
    }

    private void OnChannelNavigationKeyDown(object? sender, KeyEventArgs args)
    {
        if (args is { Key: Key.Escape, Source: Button row } && ToolTip.GetIsOpen(row))
        {
            ToolTip.SetIsOpen(row, false);
            args.Handled = true;
            return;
        }

        if (args.Key != Key.Tab || (args.KeyModifiers & ~KeyModifiers.Shift) != KeyModifiers.None ||
            sender is not ItemsControl list || args.Source is not Button focused ||
            DataContext is not MainWindowViewModel model) return;

        var container = focused.GetVisualAncestors().OfType<Control>()
            .FirstOrDefault(control => list.IndexFromContainer(control) >= 0);
        if (container is null) return;
        var reverse = args.KeyModifiers == KeyModifiers.Shift;
        var currentButtons = FocusableNavigationButtons(container);
        if (!ReferenceEquals(focused, reverse ? currentButtons.FirstOrDefault() : currentButtons.LastOrDefault()))
            return;

        var rows = model.ChannelNavigationRows;
        var step = reverse ? -1 : 1;
        for (var index = list.IndexFromContainer(container) + step; index >= 0 && index < rows.Count; index += step)
        {
            if (rows[index] is ChannelNavigationHeading or Models.Chat.ChatChannelItem { IsCategory: true }) continue;
            // Avalonia already traverses realized rows and lets Tab leave the panel at either end.
            if (list.ContainerFromIndex(index) is { } realized)
            {
                if (FocusableNavigationButtons(realized).Any()) return;
                continue;
            }

            list.ScrollIntoView(index);
            if (list.ContainerFromIndex(index) is not { } adjacent) return;
            var buttons = FocusableNavigationButtons(adjacent);
            var target = reverse ? buttons.LastOrDefault() : buttons.FirstOrDefault();
            if (target is null) continue;
            if (target.Focus(NavigationMethod.Tab, args.KeyModifiers)) args.Handled = true;
            return;
        }
    }

    private static IEnumerable<Button> FocusableNavigationButtons(Control container)
    {
        return container.GetVisualDescendants().OfType<Button>()
            .Where(button => button is { Focusable: true, IsEffectivelyVisible: true, IsEffectivelyEnabled: true });
    }
}
