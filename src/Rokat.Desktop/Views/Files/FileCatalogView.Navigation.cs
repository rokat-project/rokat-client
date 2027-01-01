using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Views.Files;

public sealed partial class FileCatalogView
{
    private int _pathSlots = -1;

    internal bool FocusSearch() => CatalogSearch.IsEffectivelyEnabled && CatalogSearch.Focus(NavigationMethod.Tab);

    private void OnCatalogPathSizeChanged(object? _, SizeChangedEventArgs args)
    {
        // Reserve the current folder's space first, then budget for capped ancestor labels.
        var slots = Math.Clamp((int)((args.NewSize.Width - 136) / 146), 0, 8);
        if (slots == _pathSlots) return;
        _pathSlots = slots;
        UpdateCatalogPath();
    }

    private void OnBreadcrumbsChanged(object? sender, NotifyCollectionChangedEventArgs args) => UpdateCatalogPath();

    private void UpdateCatalogPath()
    {
        if (_observed is not { } model || model.Breadcrumbs.Count == 0) return;
        var path = model.Breadcrumbs;
        var fullPath = string.Join(" / ", path.Select(crumb => LocalizationService.Current.Render(crumb.Name)));
        CurrentCatalogFolder.Text = LocalizationService.Current.Render(path[^1].Name);
        ToolTip.SetTip(CurrentCatalogFolder, fullPath);

        var ancestorCount = path.Count - 1;
        var shown = Math.Min(Math.Max(0, _pathSlots), ancestorCount);
        var overflow = shown < ancestorCount;
        if (overflow) shown = Math.Max(0, shown - 1);
        CatalogAncestors.Children.Clear();
        for (var index = 0; index < shown; index++)
        {
            var crumb = path[index];
            var name = LocalizationService.Current.Render(crumb.Name);
            var button = new Button
            {
                Classes = { "quiet" },
                Padding = new Thickness(6, 4),
                MaxWidth = 132,
                Content = new TextBlock { Text = name, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis },
                Command = model.BreadcrumbCommand,
                CommandParameter = crumb
            };
            ToolTip.SetTip(button, name);
            CatalogAncestors.Children.Add(button);
            CatalogAncestors.Children.Add(new TextBlock
            {
                Text = "/",
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Opacity = .65
            });
        }

        if (HiddenCatalogAncestors.Flyout is MenuFlyout { IsOpen: true } previous)
            UiPopupMotion.HideImmediately(previous);
        HiddenCatalogAncestors.IsVisible = overflow;
        HiddenCatalogAncestors.Flyout = null;
        if (!overflow) return;
        var menu = new MenuFlyout();
        for (var index = shown; index < ancestorCount; index++)
        {
            var crumb = path[index];
            menu.Items.Add(new MenuItem
            {
                Header = LocalizationService.Current.Render(crumb.Name),
                Command = model.BreadcrumbCommand,
                CommandParameter = crumb
            });
        }

        HiddenCatalogAncestors.Flyout = menu;
    }

    private void OnClearCatalogSearch(object? _, RoutedEventArgs args) => ClearCatalogSearch();

    private void OnCatalogSearchKeyDown(object? _, KeyEventArgs args)
    {
        if (args.Key != Key.Escape || _observed is not { HasSearch: true }) return;
        ClearCatalogSearch();
        args.Handled = true;
    }

    private void ClearCatalogSearch()
    {
        if (_observed is { } model) model.Search = string.Empty;
        CatalogSearch.Focus();
    }
}
