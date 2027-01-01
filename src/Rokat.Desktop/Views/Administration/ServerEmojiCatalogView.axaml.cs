using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.Views.Administration;

/// <summary>Supplies the desktop file picker used by the server emoji catalog.</summary>
public sealed partial class ServerEmojiCatalogView : UserControl
{
    public Func<CancellationToken, Func<string, Task>, Task> ImagePicker { get; }
    public Func<CancellationToken, Func<IReadOnlyList<string>, Task>, Task> ImagesPicker { get; }

    public ServerEmojiCatalogView()
    {
        ImagePicker = (token, consume) => PickImageAsync(consume, token);
        ImagesPicker = PickImagesAsync;
        InitializeComponent();
        RenameInput.AddHandler(KeyDownEvent, OnRenameKeyDown, RoutingStrategies.Tunnel);
    }

    private void OnRenameKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not ServerEmojiCatalogViewModel { IsRenaming: true } model) return;
        if (ShortcutBindings.Matches(ShortcutAction.Dismiss, e))
        {
            model.CancelRenameCommand.Execute(null);
            e.Handled = true;
        }
        else if (e is { Key: Key.Enter, KeyModifiers: KeyModifiers.None } ||
            ShortcutBindings.Matches(ShortcutAction.SaveOrSubmit, e))
        {
            if (model.SaveRenameCommand.CanExecute(null)) model.SaveRenameCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnRenameClick(object? sender, RoutedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!RenameInput.IsEffectivelyVisible) return;
            RenameInput.BringIntoView();
            RenameInput.Focus();
            RenameInput.SelectAll();
        }, DispatcherPriority.Loaded);
    }

    private async Task PickImagesAsync(CancellationToken cancellationToken, Func<IReadOnlyList<string>, Task> consume)
    {
        if (TopLevel.GetTopLevel(this) is not { } owner) return;
        var context = DataContext;
        cancellationToken.ThrowIfCancellationRequested();
        var files = await owner.OpenFilePickerFromLocalFolderAsync(new FilePickerOpenOptions
        {
            Title = Localization.Strings.Get("UiAddEmoji"),
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("PNG / WebP / GIF") { Patterns = ["*.png", "*.webp", "*.gif"] }]
        }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!this.IsAttachedToVisualTree() || !ReferenceEquals(DataContext, context) || files.Length == 0) return;
        await consume(files.Select(file => file.Path).ToArray());
    }

    private async Task PickImageAsync(Func<string, Task> consume, CancellationToken cancellationToken)
    {
        if (TopLevel.GetTopLevel(this) is not { } storage) return;
        var owner = DataContext;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = await storage.OpenSingleFileAsync(Localization.Strings.Get("UiAddEmoji"),
                cancellationToken,
                [new FilePickerFileType("PNG / WebP / GIF") { Patterns = ["*.png", "*.webp", "*.gif"] }]);
            if (file is null || !IsCurrent()) return;
            cancellationToken.ThrowIfCancellationRequested();
            var path = file.Path;
            await consume(path);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested || !IsCurrent())
        {
        }
        return;

        bool IsCurrent() => this.IsAttachedToVisualTree() && ReferenceEquals(DataContext, owner);
    }
}
