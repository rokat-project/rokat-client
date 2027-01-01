using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Infrastructure.Collections;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.ViewModels.Profile;

namespace Rokat.Desktop.Views.Profile;

/// <summary>Edits the local profile with pointer or keyboard link reordering.</summary>
public sealed partial class ProfileEditorView : UserControl
{
    private ProfileEditorViewModel? _editor;
    private IPointer? _linkPointer;
    private readonly VerticalReorderDrag<Models.Profile.ProfileLinkEditorItem> _linkDrag = new();

    public ProfileEditorView()
    {
        InitializeComponent();
        this.ObserveAttachedDataContext<ProfileEditorViewModel>(ObserveEditor);
        AddHandler(PointerMovedEvent, OnLinkPointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnLinkPointerReleased, RoutingStrategies.Tunnel);
        PointerCaptureLost += (_, _) => ResetLinkDrag();
    }

    private void ObserveEditor(ProfileEditorViewModel? editor)
    {
        if (ReferenceEquals(_editor, editor)) return;
        ResetLinkDrag();
        if (_editor is not null)
        {
            _editor.LinkValidationFailed -= ShowInvalidLink;
            _editor.NameValidationFailed -= ShowInvalidName;
        }
        _editor = editor;
        if (_editor is not null)
        {
            _editor.LinkValidationFailed += ShowInvalidLink;
            _editor.NameValidationFailed += ShowInvalidName;
        }
    }

    private void ShowInvalidName() => Dispatcher.UIThread.Post(() =>
    {
        if (_editor?.HasDisplayNameError != true || !IsEffectivelyVisible) return;
        DisplayNameInput.BringIntoView();
        DisplayNameInput.Focus();
    }, DispatcherPriority.Loaded);

    private void ShowInvalidLink(Models.Profile.ProfileLinkEditorItem link)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_editor?.EditingLink, link) || link.IsValid || !IsEffectivelyVisible) return;
            var name = link.ShowUrlError ? "UrlInput" : "LabelInput";
            var input = ProfileLinksList.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault(box => box.Name == name && ReferenceEquals(box.DataContext, link));
            input?.Focus();
            if (input?.Parent is Control row) row.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private void OnCancelProfileLinkEditButtonClick(object? sender, RoutedEventArgs args)
    {
        if (sender is Button { CommandParameter: Models.Profile.ProfileLinkEditorItem link })
            RestoreLinkEditFocus(link);
    }

    private void OnProfileLinkEditorKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key != Key.Escape ||
            sender is not Control { DataContext: Models.Profile.ProfileLinkEditorItem link } ||
            _editor is not { IsBusy: false } editor) return;
        editor.CancelLinkEditCommand.Execute(link);
        args.Handled = true;
        RestoreLinkEditFocus(link);
    }

    private void OnEditProfileLinkButtonClick(object? sender, RoutedEventArgs args)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_editor?.EditingLink is not { } editingLink || !this.IsAttachedToVisualTree() || !IsEffectivelyVisible) return;
            ProfileLinksList.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault(item => item.Name == "LabelInput" && ReferenceEquals(item.DataContext, editingLink))
                ?.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void RestoreLinkEditFocus(Models.Profile.ProfileLinkEditorItem link)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!this.IsAttachedToVisualTree() || !IsEffectivelyVisible) return;
            ProfileLinksList.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(item => item.Name == "EditProfileLinkButton" &&
                                        ReferenceEquals(item.DataContext, link))?
                .Focus();
            if (_editor?.Links.Contains(link) != true) AddProfileLinkButton.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void OnLinkHandlePressed(object? sender, PointerPressedEventArgs args)
    {
        if (_editor is not { IsBusy: false } editor ||
            sender is not Control { DataContext: Models.Profile.ProfileLinkEditorItem link } handle ||
            !args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var row = handle.GetVisualAncestors().OfType<Border>()
            .FirstOrDefault(item => item.Classes.Contains("profileLinkRow"));
        if (row is null || !editor.Links.Contains(link)) return;
        ResetLinkDrag();
        _linkDrag.Begin(link, row, ProfileLinksList.GetVisualDescendants().OfType<Border>()
                .Where(item => item.Classes.Contains("profileLinkRow") && item.DataContext is Models.Profile.ProfileLinkEditorItem),
            ProfileLinksList, args.GetPosition(ProfileLinksList).Y, editor.Links.IndexOf(link));
        _linkPointer = args.Pointer;
        handle.Focus();
        args.Pointer.Capture(this);
        args.Handled = true;
    }

    private void OnLinkPointerMoved(object? sender, PointerEventArgs args)
    {
        if (_linkPointer != args.Pointer || !_linkDrag.IsActive) return;
        if (_editor is not { IsBusy: false })
        {
            ResetLinkDrag();
            return;
        }

        if (!_linkDrag.Update(args.GetPosition(ProfileLinksList).Y)) return;
        args.Handled = true;
    }

    private void OnLinkPointerReleased(object? sender, PointerReleasedEventArgs args)
    {
        if (_linkPointer != args.Pointer) return;
        var link = _linkDrag.Item;
        var destination = _linkDrag.DropIndex;
        var commit = _linkDrag.IsDragging && _editor is { IsBusy: false } editor &&
                     editor.Links.SequenceEqual(_linkDrag.Items);
        ResetLinkDrag();
        if (commit && link is not null && _editor is { } current && current.MoveLinkTo(link, destination))
            RestoreLinkFocus(current, link);
        args.Handled = true;
    }

    private void OnLinkHandleKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Key == Key.Escape && _linkPointer is not null)
        {
            ResetLinkDrag();
            args.Handled = true;
            return;
        }

        if (_linkPointer is not null || args.Key is not (Key.Up or Key.Down) ||
            sender is not Control { DataContext: Models.Profile.ProfileLinkEditorItem link } ||
            _editor is not { IsBusy: false } editor) return;
        if (editor.MoveLinkByOffset(link, args.Key == Key.Up ? -1 : 1)) RestoreLinkFocus(editor, link);
        args.Handled = true;
    }

    private void RestoreLinkFocus(ProfileEditorViewModel editor,
        Models.Profile.ProfileLinkEditorItem link)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_editor, editor) || !this.IsAttachedToVisualTree()) return;
            ProfileLinksList.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(item => item.Focusable && ReferenceEquals(item.DataContext, link))?.Focus();
        });
    }

    private void ResetLinkDrag()
    {
        var pointer = _linkPointer;
        _linkPointer = null;
        _linkDrag.Reset();
        if (pointer is not null && ReferenceEquals(pointer.Captured, this)) pointer.Capture(null);
    }
}
