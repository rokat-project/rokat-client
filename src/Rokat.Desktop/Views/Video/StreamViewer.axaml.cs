using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Rokat.Media;
using Rokat.Desktop.ViewModels.Video;
using Rokat.Platform.Windows.Shell;
using Serilog;

namespace Rokat.Desktop.Views.Video;

/// <summary>Renders the same live surface and controls in the workspace, corner or separate window.</summary>
public sealed partial class StreamViewer : UserControl
{
    private static long _nextSurfaceId;
    private static readonly Cursor ResizeNorthWest = new(StandardCursorType.TopLeftCorner);
    private static readonly Cursor ResizeNorthEast = new(StandardCursorType.TopRightCorner);
    private static readonly Cursor ResizeVertical = new(StandardCursorType.SizeNorthSouth);
    private static readonly Cursor ResizeHorizontal = new(StandardCursorType.SizeWestEast);
    private static readonly TimeSpan ControlsIdleTimeout = TimeSpan.FromSeconds(5);
    private readonly DispatcherTimer _controlsIdleTimer = new();
    private readonly long _surfaceId = Interlocked.Increment(ref _nextSurfaceId);
    private long _lastControlsActivity;
    private Point? _lastPointerPosition;
    private VideoViewModel? _reportedModel;
    private readonly List<Visual> _visibilityOwners = [];
    private TopLevel? _displayTopLevel;
    private bool _keepDisplayOn;
    private WindowsDisplayRequest? _displayRequest;

    public StreamViewer()
    {
        InitializeComponent();
        _controlsIdleTimer.Tick += OnControlsIdle;
        // Observe motion over buttons and sliders even when their handlers consume it.
        AddHandler(PointerMovedEvent, OnSurfacePointerMoved, RoutingStrategies.Tunnel, true);
        ViewerControls.AddHandler(KeyDownEvent, (_, _) => ViewerControls.Classes.Set("keyboardFocus", true),
            RoutingStrategies.Tunnel);
        StreamSurface.PropertyChanged += OnDisplayPropertyChanged;
        DataContextChanged += (_, _) => ReportSurface();
    }

    internal void SetPresentationActive(bool active) => ViewerControls.IsVisible = active;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs args)
    {
        base.OnAttachedToVisualTree(args);
        foreach (var visual in this.GetSelfAndVisualAncestors())
        {
            _visibilityOwners.Add(visual);
            visual.PropertyChanged += OnDisplayPropertyChanged;
        }

        _displayTopLevel = TopLevel.GetTopLevel(this);
        if (_displayTopLevel is not null) _displayTopLevel.ScalingChanged += OnDisplayScalingChanged;
        if (_displayTopLevel is Window window && OperatingSystem.IsWindows())
            Win32Properties.AddWndProcHookCallback(window, OnWindowMessage);
        ReportSurface();
    }

    private void OnDisplayScalingChanged(object? sender, EventArgs args)
    {
        ReportSurface();
    }

    private void OnDisplayPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == IsVisibleProperty || (args.Property == BoundsProperty &&
                                                   ReferenceEquals(sender, StreamSurface))
                                               || sender is TopLevel) ReportSurface();
    }

    private void ReportSurface()
    {
        var top = _displayTopLevel;
        var model = top is null ? null : DataContext as VideoViewModel;
        if (!ReferenceEquals(_reportedModel, model))
        {
            DetachReportedModel();
            _reportedModel = model;
            if (_reportedModel is not null) _reportedModel.PropertyChanged += OnReportedModelChanged;
        }

        var visible = top is not null && this.GetSelfAndVisualAncestors().All(visual => visual.IsVisible)
                                      && top is not Window { WindowState: WindowState.Minimized };
        var size = StreamSurface.Bounds.Size;
        UpdateDisplayRequest(visible && size is { Width: > 0, Height: > 0 } &&
                             model is { SelectedStream.IsLocal: false, IsSelectedStreamPending: false });
        if (_reportedModel is not { } reported) return;

        var scaling = top?.RenderScaling ?? 1;
        MediaVideoDisplaySize? displaySize = null;
        if (visible && double.IsFinite(size.Width) && double.IsFinite(size.Height) &&
            double.IsFinite(scaling) && size is { Width: > 0, Height: > 0 } && scaling > 0)
        {
            static int Pixels(double value)
            {
                return (int)(Math.Ceiling(Math.Clamp(value, 1, 16_384) / 32) * 32);
            }

            displaySize = new MediaVideoDisplaySize(Pixels(size.Width * scaling), Pixels(size.Height * scaling));
        }

        reported.ReportViewerSurface(_surfaceId, displaySize);
    }

    private void OnReportedModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(VideoViewModel.SelectedStream) or nameof(VideoViewModel.IsSelectedStreamPending))
            ReportSurface();
    }

    private void DetachReportedModel()
    {
        if (_reportedModel is null) return;
        _reportedModel.PropertyChanged -= OnReportedModelChanged;
        _reportedModel.ReportViewerSurface(_surfaceId, null);
        _reportedModel = null;
    }

    private void UpdateDisplayRequest(bool keepDisplayOn)
    {
        if (_keepDisplayOn == keepDisplayOn || !OperatingSystem.IsWindows()) return;
        _keepDisplayOn = keepDisplayOn;
        if (!keepDisplayOn)
        {
            _displayRequest?.Dispose();
            _displayRequest = null;
            return;
        }

        try
        {
            _displayRequest = WindowsDisplayRequest.Acquire("Rokat stream playback");
        }
        catch (Win32Exception exception)
        {
            Log.Warning(exception, "Could not keep the display on during stream playback");
        }
    }

    private nint OnWindowMessage(nint window, uint message, nint wParam, nint lParam, ref bool handled)
    {
        if (!_keepDisplayOn || !WindowsDisplayRequest.IsResumeMessage(message, wParam)) return 0;

        // Windows ends power requests when the user puts the computer to sleep.
        UpdateDisplayRequest(false);
        ReportSurface();

        return 0;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs args)
    {
        foreach (var owner in _visibilityOwners) owner.PropertyChanged -= OnDisplayPropertyChanged;
        _visibilityOwners.Clear();
        if (_displayTopLevel is not null) _displayTopLevel.ScalingChanged -= OnDisplayScalingChanged;
        if (_displayTopLevel is Window window && OperatingSystem.IsWindows())
            Win32Properties.RemoveWndProcHookCallback(window, OnWindowMessage);
        _displayTopLevel = null;
        DetachReportedModel();
        UpdateDisplayRequest(false);
        HideControls();
        _lastPointerPosition = null;
        base.OnDetachedFromVisualTree(args);
    }

    private void OnControlsIdle(object? sender, EventArgs args)
    {
        _controlsIdleTimer.Stop();
        var remaining = ControlsIdleTimeout - Stopwatch.GetElapsedTime(_lastControlsActivity);
        if (remaining <= TimeSpan.Zero)
        {
            HideControls();
        }
        else
        {
            _controlsIdleTimer.Interval = remaining;
            _controlsIdleTimer.Start();
        }
    }

    private void HideControls()
    {
        _controlsIdleTimer.Stop();
        StreamSurface.Classes.Remove("controlsActive");
        Cursor = null;
        if (ViewerControls.IsKeyboardFocusWithin && !ViewerControls.Classes.Contains("keyboardFocus"))
            _displayTopLevel?.FocusManager.Focus(null);

        // Tooltips have their own popup and can outlive the hidden controls.
        foreach (var control in ViewerControls.GetVisualDescendants().OfType<Control>().Where(ToolTip.GetIsOpen))
            control.ClearValue(ToolTip.IsOpenProperty);
    }

    private void OnControlsFocusChanged(object? sender, FocusChangedEventArgs args)
    {
        ViewerControls.Classes.Set("keyboardFocus",
            args.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional);
        // Restoring focus after fullscreen or window activation only reveals the controls temporarily.
        if (args.NavigationMethod == NavigationMethod.Unspecified) ShowControlsUntilIdle();
    }

    private void ShowControlsUntilIdle()
    {
        _lastControlsActivity = Stopwatch.GetTimestamp();
        StreamSurface.Classes.Set("controlsActive", true);
        if (_controlsIdleTimer.IsEnabled) return;
        _controlsIdleTimer.Interval = ControlsIdleTimeout;
        _controlsIdleTimer.Start();
    }

    private WindowEdge? ResizeEdge(PointerEventArgs args)
    {
        var point = args.GetPosition(this);
        const double grip = 6;
        var left = point.X < grip;
        var right = point.X >= Bounds.Width - grip;
        var top = point.Y < grip;
        var bottom = point.Y >= Bounds.Height - grip;
        return (left, right, top, bottom) switch
        {
            (true, _, true, _) => WindowEdge.NorthWest,
            (_, true, true, _) => WindowEdge.NorthEast,
            (true, _, _, true) => WindowEdge.SouthWest,
            (_, true, _, true) => WindowEdge.SouthEast,
            (true, _, _, _) => WindowEdge.West,
            (_, true, _, _) => WindowEdge.East,
            (_, _, true, _) => WindowEdge.North,
            (_, _, _, true) => WindowEdge.South,
            _ => null
        };
    }

    private void OnSurfacePointerPressed(object? sender, PointerPressedEventArgs args)
    {
        if (DataContext is not VideoViewModel model ||
            !args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (args.Source is Visual source &&
            source.GetSelfAndVisualAncestors().Any(control => control is Button or Slider or Thumb)) return;
        if (!model.IsViewerDetached)
        {
            if (model.IsViewerMinimized && args.ClickCount == 1)
            {
                this.FindAncestorOfType<StreamViewerHost>()?.BeginCornerDrag(args);
                return;
            }
            if (args.ClickCount != 2) return;
            model.ToggleViewerFullscreenCommand.Execute(null);
            args.Handled = true;
            return;
        }

        if (TopLevel.GetTopLevel(this) is not Window window) return;
        if (!model.IsDetachedFullscreen && ResizeEdge(args) is { } edge) window.BeginResizeDrag(edge, args);
        else if (args.ClickCount == 2) model.ExpandViewerCommand.Execute(null);
        else if (!model.IsDetachedFullscreen) window.BeginMoveDrag(args);
        args.Handled = true;
    }

    private void OnSurfacePointerMoved(object? sender, PointerEventArgs args)
    {
        var position = args.GetPosition(StreamSurface);
        if (!new Rect(StreamSurface.Bounds.Size).Contains(position)) return;
        if (_lastPointerPosition != position)
        {
            _lastPointerPosition = position;
            ShowControlsUntilIdle();
            ViewerControls.Classes.Remove("keyboardFocus");
        }

        var edge = DataContext is VideoViewModel { IsViewerDetached: true, IsDetachedFullscreen: false }
            ? ResizeEdge(args)
            : null;
        Cursor = edge switch
        {
            WindowEdge.NorthWest or WindowEdge.SouthEast => ResizeNorthWest,
            WindowEdge.NorthEast or WindowEdge.SouthWest => ResizeNorthEast,
            WindowEdge.North or WindowEdge.South => ResizeVertical,
            WindowEdge.West or WindowEdge.East => ResizeHorizontal,
            _ => null
        };
    }

    private void OnSurfacePointerExited(object? sender, PointerEventArgs args)
    {
        HideControls();
        _lastPointerPosition = null;
    }
}
