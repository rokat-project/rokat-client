using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.ViewModels.Video;

namespace Rokat.Desktop.Views.Video;

/// <summary>Owns a borderless desktop viewer, fullscreen state and return to its original in-app placement.</summary>
public sealed partial class StreamViewerHost : UserControl
{
    private VideoViewModel? _model;
    private Window? _viewerWindow;
    private Window? _mainWindow;
    private readonly TranslateTransform _offset = new();
    private IPointer? _dragPointer;
    private Point _grabPoint;
    private WindowState _beforeFullscreen = WindowState.Normal;

    public StreamViewerHost()
    {
        InitializeComponent();
        RenderTransform = _offset;
        PropertyChanged += (_, args) =>
        {
            if (args.Property == BoundsProperty) MoveCorner(_offset.X, _offset.Y);
        };
        CornerContentHost.PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty && !CornerContentHost.IsVisible && _model?.IsViewerMinimized != true)
                CornerContentHost.Content = null;
        };
        AttachedToVisualTree += (_, _) =>
        {
            _mainWindow = TopLevel.GetTopLevel(this) as Window;
            if (_mainWindow is not null) _mainWindow.Closed += OnMainWindowClosed;
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (_mainWindow is not null) _mainWindow.Closed -= OnMainWindowClosed;
            _mainWindow = null;
        };
        this.ObserveAttachedDataContext<VideoViewModel>(ObserveModel);
    }

    /// <summary>Captures a drag on the video or title after the viewer has excluded interactive controls.</summary>
    internal void BeginCornerDrag(PointerPressedEventArgs args)
    {
        if (_dragPointer is not null) return;
        _grabPoint = args.GetPosition(this);
        _dragPointer = args.Pointer;
        args.Pointer.Capture(this);
        args.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (e.Pointer != _dragPointer) return;
        var delta = e.GetPosition(this.GetVisualParent()) - Bounds.Position;
        MoveCorner(delta.X - _grabPoint.X, delta.Y - _grabPoint.Y);
        e.Handled = true;
    }

    private void MoveCorner(double x, double y)
    {
        // The untransformed host is anchored at the bottom right of the workspace.
        _offset.X = Math.Clamp(x, Math.Min(0, Margin.Left - Bounds.X), 0);
        _offset.Y = Math.Clamp(y, Math.Min(0, Margin.Top - Bounds.Y), 0);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer != _dragPointer) return;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        if (e.Pointer == _dragPointer) _dragPointer = null;
        base.OnPointerCaptureLost(e);
    }

    private void ObserveModel(VideoViewModel? model)
    {
        if (ReferenceEquals(_model, model)) return;
        DetachModel();
        _model = model;
        if (model is null) return;
        model.PropertyChanged += OnModelChanged;
        model.ViewerExpandRequested += RestoreMainWindow;
        model.ViewerReturned += RestoreMainWindow;
        model.ViewerFullscreenRequested += ToggleFullscreen;

        UpdateWindow();
        UpdateCornerContent();
    }

    private void DetachModel()
    {
        _dragPointer?.Capture(null);
        if (_model is not null)
        {
            _model.PropertyChanged -= OnModelChanged;
            _model.ViewerExpandRequested -= RestoreMainWindow;
            _model.ViewerReturned -= RestoreMainWindow;
            _model.ViewerFullscreenRequested -= ToggleFullscreen;
        }

        CloseWindow();
        CornerContentHost.Content = null;
        _model = null;
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, _model)) return;
        switch (args.PropertyName)
        {
            case nameof(VideoViewModel.IsViewerMinimized):
                UpdateCornerContent();
                break;
            case nameof(VideoViewModel.IsViewerDetached) or nameof(VideoViewModel.SelectedStream):
                UpdateWindow();
                break;
        }
    }

    private void UpdateCornerContent()
    {
        var minimized = _model?.IsViewerMinimized == true;
        if (!minimized) _dragPointer?.Capture(null);
        if (minimized) CornerContentHost.Content ??= new StreamViewer();
        if (CornerContentHost.Content is StreamViewer viewer) viewer.SetPresentationActive(minimized);
    }

    private void UpdateWindow()
    {
        if (_model?.IsViewerDetached != true)
        {
            CloseWindow();
            return;
        }

        if (_viewerWindow is not null) return;
        var window = new DetachedStreamWindow { DataContext = _model };
        _viewerWindow = window;
        window.Closed += OnViewerWindowClosed;
        window.PropertyChanged += OnViewerWindowChanged;
        window.AddHandler(KeyDownEvent, OnViewerKeyDown, RoutingStrategies.Tunnel);
        // An independent window stays usable on another monitor while the main workspace is minimized.
        window.Show();
        UpdateVisibility();
    }

    private void OnViewerWindowChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (!(args.Property == IsVisibleProperty || args.Property == Window.WindowStateProperty)) return;

        _model?.SetDetachedFullscreen(_viewerWindow?.WindowState == WindowState.FullScreen);
        UpdateVisibility();
    }

    private void UpdateVisibility()
    {
        _model?.SetDetachedVideoVisible(
            _viewerWindow is { IsVisible: true } window && window.WindowState != WindowState.Minimized);
    }

    private void OnViewerWindowClosed(object? sender, EventArgs args)
    {
        if (_viewerWindow is not { } window) return;
        window.Closed -= OnViewerWindowClosed;
        window.PropertyChanged -= OnViewerWindowChanged;
        window.RemoveHandler(KeyDownEvent, OnViewerKeyDown);
        _viewerWindow = null;
        _model?.SetDetachedFullscreen(false);
        _model?.SetDetachedVideoVisible(false);
        if (_model is not null) _ = _model.StopWatchingCommand.ExecuteAsync(null);
    }

    private void CloseWindow()
    {
        if (_viewerWindow is not { } window) return;
        _viewerWindow = null;
        window.Closed -= OnViewerWindowClosed;
        window.PropertyChanged -= OnViewerWindowChanged;
        window.RemoveHandler(KeyDownEvent, OnViewerKeyDown);
        window.Content = null;
        window.DataContext = null;
        window.Close();
        _model?.SetDetachedFullscreen(false);
        _model?.SetDetachedVideoVisible(false);
    }

    private void OnMainWindowClosed(object? sender, EventArgs args)
    {
        ObserveModel(null);
    }

    private void ToggleFullscreen()
    {
        if (_viewerWindow is not { } window) return;
        if (window.WindowState == WindowState.FullScreen)
        {
            window.WindowState = _beforeFullscreen;
        }
        else
        {
            _beforeFullscreen =
                window.WindowState == WindowState.Maximized ? WindowState.Maximized : WindowState.Normal;
            window.WindowState = WindowState.FullScreen;
        }
    }

    private void OnViewerKeyDown(object? sender, KeyEventArgs args)
    {
        if (!ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any) ||
            _viewerWindow?.WindowState != WindowState.FullScreen) return;
        args.Handled = true;
        ToggleFullscreen();
    }

    private void RestoreMainWindow()
    {
        if (_mainWindow is null) return;
        if (!_mainWindow.IsVisible) _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized) _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }
}
