using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Rokat.Desktop.Services.Files;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Stages clipboard and dropped files only in the conversation that received the gesture.</summary>
public sealed partial class DirectMessagesView
{
    private bool _pastePending;

    private void AttachFileDrop()
    {
        DragDrop.SetAllowDrop(ConversationPane, true);
        ConversationPane.AddHandler(DragDrop.DragEnterEvent, OnFileDragOver, RoutingStrategies.Bubble, true);
        ConversationPane.AddHandler(DragDrop.DragOverEvent, OnFileDragOver, RoutingStrategies.Bubble, true);
        ConversationPane.AddHandler(DragDrop.DragLeaveEvent, OnFileDragLeave, RoutingStrategies.Bubble, true);
        ConversationPane.AddHandler(DragDrop.DropEvent, OnFileDrop, RoutingStrategies.Bubble, true);
    }

    private void OnFileDragOver(object? sender, DragEventArgs args)
    {
        if (!args.DataTransfer.Contains(DataFormat.File)) return;
        var allowed = _historyOwner is { CanCompose: true, ShowConversation: true, ShowConversationPane: true };
        FileDropOverlay.IsVisible = allowed;
        args.DragEffects = allowed ? DragDropEffects.Copy : DragDropEffects.None;
        args.Handled = true;
    }

    private void OnFileDragLeave(object? sender, DragEventArgs args) => FileDropOverlay.IsVisible = false;

    private void OnFileDrop(object? sender, DragEventArgs args)
    {
        FileDropOverlay.IsVisible = false;
        if (!args.DataTransfer.Contains(DataFormat.File)) return;
        args.Handled = true;
        args.DragEffects = DragDropEffects.None;
        if (_historyOwner is not { CanCompose: true, ShowConversation: true, ShowConversationPane: true } model) return;
        try
        {
            var paths = ChatClipboard.LocalFiles(args.DataTransfer.TryGetFiles());
            if (paths.Length == 0) return;
            model.StageFiles(new ChatClipboardContent(paths));
            args.DragEffects = DragDropEffects.Copy;
        }
        catch (Exception)
        {
            model.ReportFilePickerError();
        }
    }

    private async Task PasteComposerAsync(DirectMessagesViewModel model)
    {
        if (_pastePending || model.Selected is not { } selection || _viewLifetime is not { } lifetime ||
            TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        var version = model.ConversationVersion;
        _pastePending = true;
        try
        {
            var content = await ChatClipboard.ReadAsync(clipboard, IsCurrent);
            if (content is null) return;
            if (!IsCurrent()) content.Image?.Dispose();
            else if (content.Paths.Count == 0) content.PasteText(Compose);
            else model.StageFiles(content);
        }
        catch (Exception)
        {
            if (IsCurrent()) model.ReportFilePickerError();
        }
        finally { _pastePending = false; }

        return;

        bool IsCurrent() => !lifetime.IsCancellationRequested && ReferenceEquals(model, _historyOwner) &&
            version == model.ConversationVersion && model.IsViewingConversation(selection.Key) && model.CanCompose &&
            Compose is { IsEffectivelyEnabled: true, IsReadOnly: false, IsKeyboardFocusWithin: true };
    }
}
