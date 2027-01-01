using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Presentation;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Provides local file selection and dropping for a forum topic draft.</summary>
public sealed partial class ForumView : UserControl
{
    private long _dropGeneration;

    internal void RestoreComposerFocus()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (ForumNewPostButton.IsEnabled) ForumNewPostButton.Focus(NavigationMethod.Tab);
            else ForumSearchInput.Focus();
        });
    }

    internal void RestoreSettingsFocus()
    {
        Dispatcher.UIThread.Post(() => ForumSettingsButton.Focus(NavigationMethod.Tab));
    }

    public ForumView()
    {
        InitializeComponent();
        // Scroll the filters and saved draft before they displace the topic list.
        SizeChanged += (_, args) => ForumHeaderScroll.MaxHeight = Math.Max(72, args.NewSize.Height - 184);
        DetachedFromVisualTree += (_, _) => _dropGeneration++;
        DataContextChanged += (_, _) => _dropGeneration++;
        ForumSearchInput.AddHandler(KeyDownEvent, OnForumSearchKeyDown, RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnCancelKeyDown, RoutingStrategies.Bubble);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private void OnCancelKeyDown(object? _, KeyEventArgs args)
    {
        if (args.Handled || !ShortcutBindings.Matches(ShortcutAction.Dismiss, args,
                ShortcutDefaultModifiers.Any) ||
            DataContext is not ViewModels.Chat.TextChatViewModel owner) return;
        if (owner.IsForumDraftDiscardRequested)
        {
            owner.CancelForumDraftDiscardCommand.Execute(null);
        }
        else if (owner.IsForumComposerOpen)
        {
            owner.CancelForumComposerCommand.Execute(null);
            RestoreComposerFocus();
        }
        else if (owner.IsForumChannelDeleteConfirmationOpen)
        {
            owner.CancelForumDeleteCommand.Execute(null);
            this.FindDescendantOfType<ForumSettingsView>()?.RestoreDeleteRequestFocus();
        }
        else if (owner.IsForumSettingsOpen)
        {
            owner.CancelForumSettingsCommand.Execute(null);
            RestoreSettingsFocus();
        }
        else
        {
            return;
        }

        args.Handled = true;
    }

    private void OnForumSearchKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Handled || !ShortcutBindings.Matches(ShortcutAction.SearchForum, args) ||
            DataContext is not ViewModels.Chat.TextChatViewModel owner ||
            !owner.RefreshForumCommand.CanExecute(null)) return;
        owner.RefreshForumCommand.Execute(null);
        args.Handled = true;
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs args) =>
        UiEvent.Observe(HandleEditorKeyAsync(args));

    private async Task HandleEditorKeyAsync(KeyEventArgs args)
    {
        if (args.Handled || DataContext is not ViewModels.Chat.TextChatViewModel owner ||
            owner is { IsForumComposerOpen: false, IsForumSettingsOpen: false }) return;
        if (!ShortcutBindings.Matches(ShortcutAction.SaveOrSubmit, args)) return;

        args.Handled = true;
        switch (owner)
        {
            case { IsForumComposerOpen: true, CanPublishForumDraft: true }:
                await owner.CreateForumPostCommand.ExecuteAsync(null);
                break;
            case { IsForumSettingsOpen: true, CanEditForumSettingsForm: true }:
                await owner.SaveForumSettingsCommand.ExecuteAsync(null);
                if (!owner.IsForumSettingsOpen) RestoreSettingsFocus();
                break;
        }
    }

    private void OnDragOver(object? sender, DragEventArgs args)
    {
        args.DragEffects = DataContext is ViewModels.Chat.TextChatViewModel { CanAttachForumFiles: true } &&
                           args.DataTransfer.Contains(DataFormat.File)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        args.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs args) =>
        UiEvent.Observe(HandleDropAsync(args));

    private async Task HandleDropAsync(DragEventArgs args)
    {
        args.Handled = true;
        if (DataContext is not ViewModels.Chat.TextChatViewModel { CanAttachForumFiles: true } owner) return;

        string[] paths;
        try
        {
            paths = args.DataTransfer.TryGetFiles()?.OfType<IStorageFile>()
                .Select(file => file.TryGetLocalPath()).OfType<string>().ToArray() ?? [];
        }
        catch (Exception error) when (error is COMException or IOException or UnauthorizedAccessException
                                          or InvalidOperationException)
        {
            if (ReferenceEquals(DataContext, owner) && owner.CanAttachForumFiles) owner.ShowForumAttachmentError();
            return;
        }

        var generation = _dropGeneration;
        await owner.SelectForumFilesFromDropAsync(paths, () => generation == _dropGeneration &&
                                                               ReferenceEquals(DataContext, owner));
    }
}
