using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Client.Core.Files;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.ViewModels.Files;
using Rokat.Platform.Windows.Files;

namespace Rokat.Desktop.Views.Files;

/// <summary>Bridges catalog transfers to file selection while keeping server state and commands in the view model.</summary>
public sealed partial class FileCatalogView : UserControl
{
    private readonly DownloadFileSaver _downloads = new(new WindowsDownloadDirectoryProvider());
    private FileCatalogViewModel? _observed;
    private Func<CancellationToken, Func<IReadOnlyList<string>, Task>, Task>? _uploadFilePicker;
    private ImageViewer? _viewer;
    private FileVideoViewer? _videoViewer;
    private FileContentViewer? _contentViewer;
    private OverlayLayer? _viewerLayer;
    private Window? _viewerWindow;
    private Control? _focusBeforeViewer;

    public FileCatalogView()
    {
        InitializeComponent();
        EditorOverlay.PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty && !EditorOverlay.IsVisible && _editor is null)
                EditorHost.Content = null;
        };
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        this.ObserveAttachedDataContext<FileCatalogViewModel>(ObserveModel);
        AttachedToVisualTree += (_, _) =>
            Strings.CultureMessenger.Register<FileCatalogView, Strings.CultureChangedMessage>(this,
                static (recipient, _) => recipient.OnCultureChanged());
        DetachedFromVisualTree += (_, _) =>
            Strings.CultureMessenger.Unregister<Strings.CultureChangedMessage>(this);
    }

    private void OnDragOver(object? sender, DragEventArgs args)
    {
        args.DragEffects = UiMotion.GetIsShown(EditorOverlay) != true &&
                           DataContext is FileCatalogViewModel { CanUpload: true } &&
                           args.DataTransfer.Contains(DataFormat.File)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        args.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs args) =>
        UiEvent.Observe(HandleDropAsync(args));

    private async Task HandleDropAsync(DragEventArgs args)
    {
        if (UiMotion.GetIsShown(EditorOverlay) == true ||
            DataContext is not FileCatalogViewModel { CanUpload: true } model) return;
        args.Handled = true;
        await model.UploadDroppedFilesAsync(() => args.DataTransfer.TryGetFiles()?.OfType<IStorageFile>()
            .Select(file => file.TryGetLocalPath())
            .ToArray() ?? []);
    }

    private async Task PickUploadFilesAsync(Func<IReadOnlyList<string>, Task> consume, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (TopLevel.GetTopLevel(this) is not { } top) return;
        var files = await top.OpenFilePickerFromLocalFolderAsync(new FilePickerOpenOptions
        {
            AllowMultiple = true,
            Title = Strings.Get("UiUpload")
        }, cancellationToken, RecentFileDirectories.Catalog);
        cancellationToken.ThrowIfCancellationRequested();
        RecentFileDirectories.RememberCatalog(files.Select(file => file.Path));
        await consume(files.Select(file => file.Path).ToArray());
    }

    private void OnItemDoubleTapped(object? sender, TappedEventArgs args)
    {
        if (args.Source is not Visual source || DataContext is not FileCatalogViewModel model) return;
        if (source is Button || source.GetVisualAncestors().OfType<Button>().Any()) return;
        var item = (source as Control)?.DataContext as CatalogTileItem ?? source.GetVisualAncestors().OfType<Control>()
            .Select(control => control.DataContext).OfType<CatalogTileItem>().FirstOrDefault();
        if (item is null || !model.VisibleItems.Contains(item)) return;
        model.SelectedItem = item;
        model.ActivateSelectionCommand.Execute(null);
        args.Handled = true;
    }

    private void OnItemsKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Source is Visual source && (source is Button || source.GetVisualAncestors().OfType<Button>().Any()))
            return;
        if (!ShortcutBindings.Matches(ShortcutAction.OpenFile, args, ShortcutDefaultModifiers.Any) ||
            DataContext is not FileCatalogViewModel model) return;
        model.ActivateSelectionCommand.Execute(null);
        args.Handled = true;
    }

    private void ObserveModel(FileCatalogViewModel? model)
    {
        if (ReferenceEquals(model, _observed)) return;
        CloseEditor();
        if (model is null) EditorHost.Content = null;
        CloseItemMenu();
        CloseViewer();
        StopObserving();
        if (model is null) return;
        _observed = model;
        model.SetDownloadFileSaver(_downloads);
        _uploadFilePicker = (token, consume) => PickUploadFilesAsync(consume, token);
        model.SetUploadFilePicker(_uploadFilePicker);
        model.PropertyChanged += OnModelPropertyChanged;
        model.Breadcrumbs.CollectionChanged += OnBreadcrumbsChanged;
        UpdateCatalogPath();
        model.PreviewRequested += OnPreviewRequested;
        model.EditorRequested += OpenEditor;
        EnsureCatalogCards();
    }

    private void EnsureCatalogCards()
    {
        // Keep the card view once created so switching layouts preserves its scroll position.
        if (_observed is { IsCardsView: true } model)
            CatalogCardsHost.Content ??= ((IDataTemplate)Resources["CatalogCardsTemplate"]!).Build(model);
    }

    private void StopObserving()
    {
        if (_observed is not { } model) return;
        var picker = _uploadFilePicker;
        _observed = null;
        _uploadFilePicker = null;
        model.PropertyChanged -= OnModelPropertyChanged;
        model.Breadcrumbs.CollectionChanged -= OnBreadcrumbsChanged;
        model.PreviewRequested -= OnPreviewRequested;
        model.EditorRequested -= OpenEditor;
        model.ClearDownloadFileSaver(_downloads);
        if (picker is not null) model.ClearUploadFilePicker(picker);
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (null or "" or nameof(FileCatalogViewModel.AccessRevision) or
            nameof(FileCatalogViewModel.IsOpen) or nameof(FileCatalogViewModel.CanRead) or
            nameof(FileCatalogViewModel.CanCreateFolder) or nameof(FileCatalogViewModel.Busy) or
            nameof(FileCatalogViewModel.SelectedItem) or nameof(FileCatalogViewModel.CanEditSelection) or
            nameof(FileCatalogViewModel.IsCardsView))) return;

        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => OnModelPropertyChanged(sender, args));
            return;
        }

        if (!ReferenceEquals(sender, _observed)) return;
        if (args.PropertyName is null or "" or nameof(FileCatalogViewModel.IsCardsView)) EnsureCatalogCards();
        if (args.PropertyName == nameof(FileCatalogViewModel.IsCardsView)) return;
        if ((_viewer is not null || _videoViewer is not null || _contentViewer is not null) &&
            (args.PropertyName is nameof(FileCatalogViewModel.AccessRevision) or nameof(FileCatalogViewModel.IsOpen) ||
             _observed is not { CanRead: true, IsOpen: true })) CloseViewer();
        if (_observed is not { CanRead: true, IsOpen: true })
        {
            CloseEditor();
            CloseItemMenu();
        }
        else if (_editor is not null && !_observed.CanCreateFolder)
        {
            CloseEditor();
        }

        UpdateItemMenu();
    }

    private void OnPreviewRequested(object? sender, CatalogFileDto file)
    {
        if (_observed is not { CanRead: true, IsOpen: true } model ||
            !ReferenceEquals(sender, model) || !ReferenceEquals(DataContext, model) ||
            !model.Files.Contains(file) || TopLevel.GetTopLevel(this) is not Window window) return;
        CloseViewer();
        var layer = OverlayLayer.GetOverlayLayer(this);
        if (layer is null) return;
        if (file.HasContent())
        {
            var content = _contentViewer = new FileContentViewer();
            content.Closed += OnViewerClosed;
            AttachViewer(content, window, layer);
            content.Open(file.DisplayName, FileContentKinds.IsText(file.DisplayName),
                (destination, token) => model.ReadCatalogContentAsync(file, null, destination, token));
            content.Focus();
            return;
        }

        var isAudio = file.IsAudio();
        if (file.IsVideo() || isAudio)
        {
            var video = _videoViewer = new FileVideoViewer();
            video.Closed += OnViewerClosed;
            AttachViewer(video, window, layer);
            video.Open(file.DisplayName, token => model.OpenVideoAsync(file, token),
                isAudio
                    ? null
                    : (size, token) => model.ReadCatalogImageAsync(file.ToAttachmentReference(), true,
                        token, size),
                async token =>
                {
                    token.ThrowIfCancellationRequested();
                    // A download already requested by the user outlives the preview.
                    await model.SaveDownloadAsync(file, CancellationToken.None);
                }, model.Downloads,
                isAudio, isAudio ? token => model.ReadAudio(file, token) : null);
            video.Focus();
            return;
        }

        if (!file.IsImage()) return;
        var images = model.Files.Where(CatalogFileExtensions.IsImage).Select(CatalogFileExtensions.ToAttachmentReference)
            .ToArray();
        var index = Array.FindIndex(images, image => image.AttachmentId == file.CatalogFileId);
        if (index < 0) return;
        var revision = model.AccessRevision;
        _viewer = new ImageViewer();
        _viewer.Closed += OnViewerClosed;
        _viewer.Dismissing += OnViewerDismissing;
        AttachViewer(_viewer, window, layer);
        var tile = FindVisibleTile(model, file.CatalogFileId);
        _viewer.Open(images, index, async (reference, preview, token, size) =>
        {
            if (!ReferenceEquals(model, DataContext) || model.AccessRevision != revision)
                throw new OperationCanceledException(token);
            return await model.ReadCatalogImageAsync(reference, preview, token, size);
        }, async (reference, token) =>
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(model, DataContext) || model.AccessRevision != revision)
                throw new OperationCanceledException(token);
            var current = model.Files.FirstOrDefault(item =>
                              item.CatalogFileId == reference.AttachmentId && item.FileId == reference.FileId)
                          ?? throw new InvalidOperationException("The catalog publication is unavailable.");
            await model.SaveDownloadAsync(current, CancellationToken.None);
        }, tile?.PreviewSurface, tile?.AcquirePreview());
        _viewer.SetDownloadProgress(model.Downloads);
        _viewer.Focus();
    }

    private Controls.Files.FileCatalogTile? FindVisibleTile(FileCatalogViewModel model, Guid fileId)
    {
        if (CatalogCardsHost.Content is not ListBox { IsEffectivelyVisible: true } cards) return null;
        var item = model.SelectedItem?.File?.CatalogFileId == fileId ? model.SelectedItem :
            model.Items.FirstOrDefault(item => item.File?.CatalogFileId == fileId);
        return item is null ? null : cards.ContainerFromItem(item)?.GetVisualDescendants()
            .OfType<Controls.Files.FileCatalogTile>().FirstOrDefault(tile => tile.IsEffectivelyVisible);
    }

    private void AttachViewer(Control viewer, Window window, OverlayLayer layer)
    {
        viewer.Width = window.ClientSize.Width;
        viewer.Height = window.ClientSize.Height;
        _viewerLayer = layer;
        _viewerWindow = window;
        _focusBeforeViewer = window.FocusManager.GetFocusedElement() as Control;
        KeyboardNavigation.SetTabNavigation(viewer, KeyboardNavigationMode.Cycle);
        layer.Children.Add(viewer);
        window.AddHandler(KeyDownEvent, OnViewerWindowKeyDown, RoutingStrategies.Tunnel, true);
        window.PropertyChanged += OnViewerWindowSizeChanged;
    }

    private void OnCultureChanged()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            CloseItemMenu();
            UpdateCatalogPath();
        });
    }

    private void OnViewerClosed(object? sender, EventArgs args)
    {
        CloseViewer();
    }

    private void OnViewerDismissing(object? sender, EventArgs args)
    {
        var focus = _focusBeforeViewer;
        _focusBeforeViewer = null;
        if (focus is { IsEffectivelyVisible: true, IsEnabled: true }) focus.Focus();
    }

    private void OnViewerWindowKeyDown(object? sender, KeyEventArgs args)
    {
        if (!ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any)) return;
        if (_videoViewer is not null || _contentViewer is not null)
        {
            args.Handled = true;
            CloseViewer();
        }
        else if (_viewer is not null)
        {
            args.Handled = true;
            _viewer.Dismiss();
        }
    }

    private void OnViewerWindowSizeChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (_viewerWindow is null || args.Property != TopLevel.ClientSizeProperty) return;
        if (_viewer is not null)
        {
            _viewer.Width = _viewerWindow.ClientSize.Width;
            _viewer.Height = _viewerWindow.ClientSize.Height;
        }

        if (_videoViewer is not null)
        {
            _videoViewer.Width = _viewerWindow.ClientSize.Width;
            _videoViewer.Height = _viewerWindow.ClientSize.Height;
        }

        if (_contentViewer is null) return;

        _contentViewer.Width = _viewerWindow.ClientSize.Width;
        _contentViewer.Height = _viewerWindow.ClientSize.Height;
    }

    private void CloseViewer()
    {
        if (_viewer is null && _videoViewer is null && _contentViewer is null) return;
        if (_contentViewer is { } content)
        {
            _contentViewer = null;
            content.Closed -= OnViewerClosed;
            content.Close();
            _viewerLayer?.Children.Remove(content);
        }

        if (_viewer is { } viewer)
        {
            _viewer = null;
            viewer.Closed -= OnViewerClosed;
            viewer.Close();
            viewer.Dismissing -= OnViewerDismissing;
            _viewerLayer?.Children.Remove(viewer);
        }

        if (_videoViewer is { } video)
        {
            _videoViewer = null;
            video.Closed -= OnViewerClosed;
            video.Close();
            _viewerLayer?.Children.Remove(video);
        }

        _viewerLayer = null;
        if (_viewerWindow is { } window)
        {
            window.RemoveHandler(KeyDownEvent, OnViewerWindowKeyDown);
            window.PropertyChanged -= OnViewerWindowSizeChanged;
        }

        _viewerWindow = null;
        var focus = _focusBeforeViewer;
        _focusBeforeViewer = null;
        if (focus is { IsEffectivelyVisible: true, IsEnabled: true }) focus.Focus();
    }
}
