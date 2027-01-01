using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Rokat.Desktop.Infrastructure.Animation;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Routes conversation navigation without taking scroll input from nested editors or previews.</summary>
internal static class ChatScrollInput
{
    public static void Attach(ListBox list, Action<bool> begin, Action<bool> finish, Action followLatest)
    {
        list.AddHandler(InputElement.ScrollGestureEvent, (_, args) =>
        {
            if (!OwnsInput(list, args.Source) || list.Scroll is not ScrollViewer viewport) return;
            InertialScrolling.State(viewport).StopScrolling();
            begin(args.Delta.Y < 0);
            finish(args.Delta.Y < 0);
        }, RoutingStrategies.Tunnel, true);
        list.AddHandler(InputElement.PointerPressedEvent, (_, args) =>
        {
            if (!IsOwnScrollBar(list, args.Source) || list.Scroll is not ScrollViewer viewport) return;
            InertialScrolling.State(viewport).StopScrolling();
            begin(false);
        }, RoutingStrategies.Tunnel, true);
        list.AddHandler(InputElement.PointerReleasedEvent, (_, args) =>
        {
            if (IsOwnScrollBar(list, args.Source)) finish(false);
        }, RoutingStrategies.Tunnel, true);
        list.AddHandler(InputElement.KeyDownEvent, (_, args) =>
        {
            if (!OwnsNavigationKey(list, args.Source) ||
                args.Key is not (Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)) return;
            if (args.Key == Key.End)
            {
                followLatest();
                return;
            }

            var up = args.Key is Key.Up or Key.PageUp or Key.Home;
            begin(up);
            finish(up);
        }, RoutingStrategies.Tunnel, true);
    }

    public static bool OwnsNavigationKey(ListBox list, object? source)
    {
        if (ReferenceEquals(source, list)) return true;
        if (!OwnsInput(list, source) || source is not Visual visual) return false;
        for (var current = visual; current is not null && current != list; current = current.GetVisualParent())
            if (current is TextBox or SelectableTextBlock or RangeBase) return false;
        return true;
    }

    private static bool OwnsInput(ListBox list, object? source) =>
        source is Visual visual && list.Scroll is ScrollViewer viewport &&
        visual.FindAncestorOfType<ScrollViewer>(includeSelf: true) == viewport;

    private static bool IsOwnScrollBar(ListBox list, object? source) =>
        OwnsInput(list, source) && source is Visual visual &&
        visual.FindAncestorOfType<ScrollBar>(includeSelf: true) is not null;
}
