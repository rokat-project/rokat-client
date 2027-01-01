using Avalonia.Controls;
using Avalonia.Input.Platform;
using Rokat.Desktop.Services.Files;
using Rokat.Desktop.Infrastructure.Presentation;

namespace Rokat.Desktop.Views.Chat;

/// <summary>Imports clipboard files and screenshots into the channel draft while preserving ordinary text paste.</summary>
public sealed partial class TextChatView
{
    private TextChatClipboardScope? _clipboardPaste;

    private void OnComposerPasting(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (args.Handled || sender is not TextBox composer ||
            DataContext is not ViewModels.Chat.TextChatViewModel) return;
        args.Handled = true;
        UiEvent.Observe(PasteComposerAsync(composer, (args as PastingFromClipboardEventArgs)?.Clipboard));
    }

    private async Task PasteComposerAsync(TextBox composer, IClipboard? source = null)
    {
        if (!_attached || !composer.IsKeyboardFocusWithin || _clipboardPaste is { } pending && pending.IsCurrent() ||
            DataContext is not ViewModels.Chat.TextChatViewModel { SelectedSummary: { } channel } model ||
            (source ?? TopLevel.GetTopLevel(this)?.Clipboard) is not { } clipboard)
            return;
        var attachmentScope = model.Composer.AttachmentScopeVersion;
        using var scope = new TextChatClipboardScope(this, composer, model.ComposerSelectionLifetime,
            () => _attached && ReferenceEquals(DataContext, model) && model.SelectedSummary?.Id == channel.Id &&
                  model.Composer.AttachmentScopeVersion == attachmentScope);
        _clipboardPaste = scope;
        ClipboardImageFile? imageFile = null;

        try
        {
            if (!model.CanAttachFiles)
            {
                var text = await clipboard.TryGetTextAsync();
                if (scope.IsCurrent()) new ChatClipboardContent([], Text: text).PasteText(composer);
                return;
            }

            var content = await ChatClipboard.ReadAsync(clipboard, scope.IsCurrent);
            if (content is null) return;
            imageFile = content.Image;
            if (content.Paths.Count == 0)
            {
                if (scope.IsCurrent()) content.PasteText(composer);
                return;
            }

            if (!scope.IsCurrent() || !model.CanAttachFiles) return;
            await model.SelectClipboardAttachmentsAsync(content.Paths, channel.Id, scope.Token);
            if (!scope.IsCurrent() || imageFile is null) return;
            var draft = model.DraftAttachments.FirstOrDefault(item => item.SourcePath == imageFile.SourcePath);
            if (draft is null) return;
            imageFile.RetainFor(draft);
            imageFile = null;
        }
        catch (Exception)
        {
            if (scope.IsCurrent() && model.CanAttachFiles) model.ShowAttachmentError();
        }
        finally
        {
            imageFile?.Dispose();
            if (ReferenceEquals(_clipboardPaste, scope)) _clipboardPaste = null;
        }
    }
}

/// <summary>Invalidates a pending clipboard read when the composer loses its original context.</summary>
internal sealed class TextChatClipboardScope : IDisposable
{
    private readonly Control _owner;
    private readonly TextBox _composer;
    private readonly CancellationTokenSource _lifetime;
    private readonly Func<bool> _matches;

    internal TextChatClipboardScope(Control owner, TextBox composer, CancellationToken selectionLifetime,
        Func<bool> matches)
    {
        _owner = owner;
        _composer = composer;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(selectionLifetime);
        _matches = matches;
        owner.DataContextChanged += Invalidate;
        owner.DetachedFromVisualTree += Invalidate;
        composer.LostFocus += Invalidate;
    }

    internal CancellationToken Token => _lifetime.Token;

    internal bool IsCurrent() => !_lifetime.IsCancellationRequested && _matches() &&
                                 _composer is { IsEffectivelyEnabled: true, IsReadOnly: false, IsKeyboardFocusWithin: true };

    private void Invalidate(object? sender, EventArgs args) => _lifetime.Cancel();

    public void Dispose()
    {
        _owner.DataContextChanged -= Invalidate;
        _owner.DetachedFromVisualTree -= Invalidate;
        _composer.LostFocus -= Invalidate;
        _lifetime.Dispose();
    }
}
