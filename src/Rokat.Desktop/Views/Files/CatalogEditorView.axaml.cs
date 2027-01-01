using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Input;

namespace Rokat.Desktop.Views.Files;

/// <summary>Hosts the catalog editor with initial focus and keyboard confirmation.</summary>
public sealed partial class CatalogEditorView : UserControl
{
    public CatalogEditorView()
    {
        InitializeComponent();
        FolderNameInput.AddHandler(KeyDownEvent, OnConfirmNameKeyDown, RoutingStrategies.Tunnel);
        RenameInput.AddHandler(KeyDownEvent, OnConfirmNameKeyDown, RoutingStrategies.Tunnel);
    }

    internal void FocusForm()
    {
        UiMotion.Reveal(EditorForm, MotionEffect.Pop);
        switch (DataContext)
        {
            case ViewModels.Files.CatalogEditorViewModel { IsCreatingFolder: true }:
                FolderNameInput.Focus();
                break;
            case ViewModels.Files.CatalogEditorViewModel { IsRenaming: true } rename:
                RenameInput.Focus();
                RenameInput.SelectionStart = 0;
                RenameInput.SelectionEnd = rename.RenameSelectionLength;
                break;
            case ViewModels.Files.CatalogEditorViewModel { IsMoving: true }:
                DestinationPicker.Focus();
                break;
            case ViewModels.Files.CatalogEditorViewModel { IsDeleteBlocked: true }:
                EditorCancel.Focus();
                break;
            default:
                EditorSubmit.Focus();
                break;
        }
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs args)
    {
        if (DataContext is not ViewModels.Files.CatalogEditorViewModel model ||
            !ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any)) return;
        if (model.CancelCommand.CanExecute(null)) model.CancelCommand.Execute(null);
        args.Handled = true;
    }

    private void OnConfirmNameKeyDown(object? sender, KeyEventArgs args)
    {
        if (sender is not TextBox { IsFocused: true } ||
            DataContext is not ViewModels.Files.CatalogEditorViewModel model ||
            !ShortcutBindings.Matches(ShortcutAction.ConfirmFileName, args, ShortcutDefaultModifiers.Any)) return;
        if (model.SubmitCommand.CanExecute(null)) model.SubmitCommand.Execute(null);
        args.Handled = true;
    }
}
