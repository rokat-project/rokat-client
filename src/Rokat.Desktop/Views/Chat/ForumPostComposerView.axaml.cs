using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Desktop.Controls.Chat;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Hosts the forum topic draft and its local attachment picker.</summary>
public sealed partial class ForumPostComposerView : UserControl
{
    private TextChatViewModel? _attachmentPickerOwner;
    private CancellationTokenSource? _attachmentPickerLifetime;

    public ForumPostComposerView()
    {
        InitializeComponent();
        ForumCustomTagInput.AddHandler(KeyDownEvent, OnCustomTagKeyDown, RoutingStrategies.Tunnel);
        Loaded += (_, _) => RefreshShortcutDisplay();
        AttachedToVisualTree += (_, _) =>
        {
            WeakReferenceMessenger.Default.Register<ForumPostComposerView, ShortcutBindingsChanged>(this,
                static (view, _) => view.RefreshShortcutDisplay());
            ObserveAttachmentPicker();
            Dispatcher.UIThread.Post(() =>
            {
                if (DataContext is TextChatViewModel { IsForumComposerOpen: true })
                    this.FindControl<TextBox>("ForumTitleInput")?.Focus();
            });
        };
        DetachedFromVisualTree += (_, _) =>
        {
            StopObservingAttachmentPicker();
            WeakReferenceMessenger.Default.UnregisterAll(this);
        };
        DataContextChanged += (_, _) =>
        {
            if (this.IsAttachedToVisualTree()) ObserveAttachmentPicker();
        };
        AddHandler(KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);
    }

    private void RefreshShortcutDisplay()
    {
        ToolTip.SetTip(ForumPublishButton, ShortcutBindings.GetDisplay(ShortcutAction.SaveOrSubmit));
    }

    private void OnCustomTagKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Handled || !ShortcutBindings.Matches(ShortcutAction.AddForumTag, args) ||
            DataContext is not TextChatViewModel owner || !owner.AddForumTagCommand.CanExecute(null)) return;
        owner.AddForumTagCommand.Execute(null);
        args.Handled = true;
    }

    private void OnComposerCancel(object? sender, RoutedEventArgs args) =>
        this.FindAncestorOfType<ForumView>()?.RestoreComposerFocus();

    private void OnDraftChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(TextChatViewModel.IsForumDraftDiscardRequested)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_attachmentPickerOwner, sender) || sender is not TextChatViewModel { IsForumComposerOpen: true } owner) return;
            (owner.IsForumDraftDiscardRequested ? CancelForumDiscardButton : DiscardForumDraftButton).Focus(NavigationMethod.Tab);
        }, DispatcherPriority.Loaded);
    }

    private void ObserveAttachmentPicker()
    {
        StopObservingAttachmentPicker();
        if (!this.IsAttachedToVisualTree() || DataContext is not TextChatViewModel owner) return;
        _attachmentPickerOwner = owner;
        owner.PropertyChanged += OnDraftChanged;
        _attachmentPickerLifetime = new CancellationTokenSource();
        owner.AttachForumAttachmentPicker(this, PickAttachmentPathsAsync, _attachmentPickerLifetime.Token);
    }

    private void StopObservingAttachmentPicker()
    {
        _attachmentPickerLifetime?.Cancel();
        if (_attachmentPickerOwner is not null) _attachmentPickerOwner.PropertyChanged -= OnDraftChanged;
        _attachmentPickerOwner?.DetachForumAttachmentPicker(this);
        _attachmentPickerOwner = null;
        _attachmentPickerLifetime?.Dispose();
        _attachmentPickerLifetime = null;
    }

    private Task<IReadOnlyList<string>> PickAttachmentPathsAsync(CancellationToken cancellationToken)
    {
        if (!this.IsAttachedToVisualTree() ||
            TopLevel.GetTopLevel(this) is not { } window)
            return Task.FromResult<IReadOnlyList<string>>([]);

        return window.PickAttachmentPathsAsync(cancellationToken);
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Handled || !ShortcutBindings.Matches(ShortcutAction.ToggleMarkdownPreview, args)) return;
        var editor = args.Source as TextBox;
        var formatting = this.FindControl<MarkdownFormattingBar>("ForumFormatting");
        if (editor?.IsKeyboardFocusWithin != true || !editor.IsEffectivelyEnabled || editor.IsReadOnly ||
            formatting?.IsFormattingAllowed != true) return;
        formatting.TogglePreview();
        args.Handled = true;
    }
}
