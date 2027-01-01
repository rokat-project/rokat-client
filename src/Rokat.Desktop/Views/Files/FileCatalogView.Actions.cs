using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Lucide.Avalonia;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.ViewModels.Files;

namespace Rokat.Desktop.Views.Files;

/// <summary>Shows catalog item menus and operation confirmations.</summary>
public sealed partial class FileCatalogView
{
    private CatalogEditorViewModel? _editor;
    private IDisposable? _editorBackground;
    private Control? _focusBeforeEditor;
    private ContextMenu? _itemMenu;
    private Control? _itemMenuTarget;
    private CatalogTileItem? _itemMenuItem;

    private void OnItemActionsClick(object? sender, RoutedEventArgs args)
    {
        if (sender is Control { DataContext: CatalogTileItem item } control)
            ShowItemMenu(control, item, false);
        args.Handled = true;
    }

    private void OnItemContextRequested(object? sender, ContextRequestedEventArgs args)
    {
        if (sender is Control { DataContext: CatalogTileItem item } control)
            ShowItemMenu(control, item, true);
        args.Handled = true;
    }

    private void OnCatalogContextRequested(object? sender, ContextRequestedEventArgs args)
    {
        // Keyboard requests originate on the focused ListBoxItem, outside its template's routed-event ancestry.
        if (!(sender is Control list && !args.TryGetPosition(list, out _) &&
            DataContext is FileCatalogViewModel { SelectedItem: { } item })) return;

        ShowItemMenu(list, item, false);
        args.Handled = true;
    }

    private void OnCardContainerClearing(object? _, ContainerClearingEventArgs args)
    {
        if (_itemMenuTarget is { } target && args.Container.IsVisualAncestorOf(target)) CloseItemMenu();
    }

    private void ShowItemMenu(Control target, CatalogTileItem item, bool atPointer)
    {
        if (UiMotion.GetIsShown(EditorOverlay) == true ||
            DataContext is not FileCatalogViewModel { CanRead: true, Busy: false } model ||
            !model.VisibleItems.Contains(item) || TopLevel.GetTopLevel(target) is not { } window ||
            target.TransformToVisual(window) is not { } transform) return;
        CloseItemMenu();
        model.SelectedItem = item;
        // A recycled row may be gone while the native popup is still arranging its exit animation.
        // Snapshot its bounds in the window before opening, including the current UI scale.
        var menu = new ContextMenu
        {
            PlacementTarget = window,
            PlacementRect = new Rect(target.Bounds.Size).TransformToAABB(transform),
            Placement = atPointer ? PlacementMode.Pointer : PlacementMode.BottomEdgeAlignedRight
        };

        Add(Strings.Get("UiOpen"), LucideIconKind.FolderOpen,
            () => model.ActivateSelectionCommand.Execute(null), item.IsFolder);
        Add(Strings.Get("UiPreview"), LucideIconKind.Image, () => model.ActivateSelectionCommand.Execute(null),
            item.IsImage || item.HasContent);
        Add(Strings.Get("UiPlay"), LucideIconKind.Play, () => model.ActivateSelectionCommand.Execute(null),
            item.IsVideo || item.IsAudio);
        if (item.File is not null)
            menu.Items.Add(new MenuItem
            {
                Header = Strings.Get("UiDownloadOriginal"),
                Icon = new LucideIcon { Kind = LucideIconKind.Download, Size = 16 },
                Command = model.DownloadFileCommand,
                CommandParameter = item
            });
        if (menu.Items.Count != 0) menu.Items.Add(new Separator { IsVisible = model.CanEditSelection });
        Add(Strings.Get("UiRename"), LucideIconKind.Pencil,
            () => model.RequestEditor(CatalogAction.Rename), allowed: model.CanEditSelection, administrative: true);
        Add(Strings.Get("UiMove"), LucideIconKind.FolderInput,
            () => model.RequestEditor(CatalogAction.Move), allowed: model.CanEditSelection, administrative: true);
        var delete = new MenuItem
        {
            Header = Strings.Get("UiDelete"),
            Icon = new LucideIcon { Kind = LucideIconKind.Trash, Size = 16 },
            IsVisible = model.CanEditSelection,
            IsEnabled = model.CanEditSelection
        };
        delete.Classes.Set("adminAction", model.IsFileManagementActionElevated);
        delete.Click += (_, _) =>
        {
            if (!ReferenceEquals(DataContext, model) || !model.VisibleItems.Contains(item) || model.Busy) return;
            model.SelectedItem = item;
            model.RequestEditor(CatalogAction.Delete);
        };
        menu.Items.Add(delete);
        _itemMenu = menu;
        _itemMenuTarget = target;
        _itemMenuItem = item;
        target.ContextMenu = menu;
        menu.Open(target);
        return;

        void Add(string label, LucideIconKind icon, Action action, bool applicable = true, bool allowed = true,
            bool administrative = false)
        {
            if (!applicable) return;
            var entry = new MenuItem
            {
                Header = label,
                Icon = new LucideIcon { Kind = icon, Size = 16 },
                IsVisible = allowed,
                IsEnabled = allowed
            };
            entry.Classes.Set("adminAction", administrative && model.IsFileManagementActionElevated);
            entry.Click += (_, _) =>
            {
                // A popup can outlive refresh or a rights change. Rebind only to its original, still visible object.
                if (!ReferenceEquals(DataContext, model) || !model.CanRead || model.Busy ||
                    !model.VisibleItems.Contains(item)) return;
                model.SelectedItem = item;
                action();
            };
            menu.Items.Add(entry);
        }
    }

    private void CloseItemMenu()
    {
        _itemMenu?.Close();
        if (_itemMenuTarget is { } target) target.ContextMenu = null;
        _itemMenu = null;
        _itemMenuTarget = null;
        _itemMenuItem = null;
    }

    private void UpdateItemMenu()
    {
        if (_itemMenu is not { } menu || DataContext is not FileCatalogViewModel model) return;
        if (model.Busy || !model.CanRead || _itemMenuItem is null || !model.VisibleItems.Contains(_itemMenuItem) ||
            !ReferenceEquals(model.SelectedItem, _itemMenuItem))
        {
            CloseItemMenu();
            return;
        }

        foreach (var entry in menu.Items.OfType<MenuItem>().TakeLast(3))
        {
            entry.IsVisible = model.CanEditSelection;
            entry.IsEnabled = model is { Busy: false, CanEditSelection: true };
            entry.Classes.Set("adminAction", model.IsFileManagementActionElevated);
        }

        foreach (var separator in menu.Items.OfType<Separator>())
            separator.IsVisible = model.CanEditSelection;
    }

    private void OpenEditor(FileCatalogViewModel model, CatalogEditorViewModel editor)
    {
        if (!ReferenceEquals(DataContext, model) || !ReferenceEquals(_observed, model))
        {
            editor.Dispose();
            return;
        }
        CloseItemMenu();
        CloseEditor();
        _editor = editor;
        editor.Closed += CloseEditor;
        _focusBeforeEditor = TopLevel.GetTopLevel(this)?.FocusManager.GetFocusedElement() as Control;
        var view = new CatalogEditorView { DataContext = editor };
        EditorHost.Content = view;
        UiMotion.SetIsShown(EditorOverlay, true);
        _editorBackground = ModalBackground.CoverPageActions(this);
        ModalBackground.SetIsCovered(CatalogSurface, true);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_editor, editor)) view.FocusForm();
        });
    }

    private void CloseEditor()
    {
        if (_editor is not { } editor) return;
        _editor = null;
        editor.Dispose();
        UiMotion.SetIsShown(EditorOverlay, false);
        _editorBackground?.Dispose();
        _editorBackground = null;
        ModalBackground.SetIsCovered(CatalogSurface, false);
        var focus = _focusBeforeEditor;
        _focusBeforeEditor = null;
        if (focus is { IsEffectivelyVisible: true, IsEnabled: true }) focus.Focus();
    }
}
