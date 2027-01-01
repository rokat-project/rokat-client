using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Rokat.Desktop.Services.Preferences;
using Rokat.Desktop.ViewModels.Overlay;

namespace Rokat.Desktop.Views.Overlay;

/// <summary>Measures the overlay preview and converts input through its Viewbox into game-relative DIP offsets.</summary>
public sealed partial class GameOverlayPreview : UserControl
{
    private const double GameWidth = 960;
    private const double GameHeight = 540;
    private const double PanelHeight = 120;
    private GameOverlaySettingsViewModel? _model;
    private IPointer? _dragPointer;
    private Point _pressPosition;
    private Point _initialOffset;
    private double? _initialModelY;
    private double _initialModelX;

    public GameOverlayPreview()
    {
        InitializeComponent();
        LayoutUpdated += OnLayoutUpdated;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ObserveModel(DataContext as GameOverlaySettingsViewModel);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ObserveModel(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree()) ObserveModel(DataContext as GameOverlaySettingsViewModel);
    }

    private void ObserveModel(GameOverlaySettingsViewModel? model)
    {
        if (ReferenceEquals(_model, model)) return;
        ReleaseDrag();
        if (_model is not null) _model.PropertyChanged -= OnModelChanged;
        _model = model;
        if (model is null) return;
        model.PropertyChanged += OnModelChanged;
        PreviewContent.Width = MeasurePreviewWidth(model.OverlayScale);
        UpdatePanelGeometry(model);
    }

    private void OnLayoutUpdated(object? sender, EventArgs args)
    {
        if (_model is not { } model) return;
        var layoutWidth = MeasurePreviewWidth(model.OverlayScale);
        if (PreviewContent.Width.Equals(layoutWidth)) return;
        PreviewContent.Width = layoutWidth;
        UpdatePanelWidth(model);
    }

    private double MeasurePreviewWidth(double scale)
    {
        var maximumWidth = Math.Min(GameWidth / scale, GameOverlayWindow.MaximumPreferredWidth);
        PreviewRows.Measure(new Size(maximumWidth, PanelHeight));
        return Math.Clamp(Math.Ceiling(PreviewRows.DesiredSize.Width),
            Math.Min(GameOverlayWindow.MinimumPreferredWidth, maximumWidth), maximumWidth);
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (_model is not { } model || !ReferenceEquals(sender, model)) return;
        switch (args.PropertyName)
        {
            case nameof(GameOverlaySettingsViewModel.OffsetX):
                UpdatePanelLeft(model);
                break;
            case nameof(GameOverlaySettingsViewModel.OffsetY):
                UpdatePanelTop(model);
                break;
            case nameof(GameOverlaySettingsViewModel.OverlayScale):
                UpdatePanelGeometry(model);
                break;
        }
    }

    private void UpdatePanelGeometry(GameOverlaySettingsViewModel model)
    {
        OverlayPanel.Height = PanelHeight * model.OverlayScale;
        UpdatePanelWidth(model);
        UpdatePanelTop(model);
    }

    private void UpdatePanelWidth(GameOverlaySettingsViewModel model)
    {
        OverlayPanel.Width = PreviewContent.Width * model.OverlayScale;
        UpdatePanelLeft(model);
    }

    private double ClampX(double x) => Math.Clamp(x, 0, Math.Max(0, GameWidth - OverlayPanel.Width));
    private double ClampY(double y) => Math.Clamp(y, 0, Math.Max(0, GameHeight - OverlayPanel.Height));

    private void UpdatePanelLeft(GameOverlaySettingsViewModel model)
    {
        var left = ClampX(model.OffsetX);
        if (!Canvas.GetLeft(OverlayPanel).Equals(left)) Canvas.SetLeft(OverlayPanel, left);
    }

    private void UpdatePanelTop(GameOverlaySettingsViewModel model)
    {
        var top = ClampY(model.OffsetY ?? GameOverlaySettingsSnapshot.DefaultTop(GameHeight, OverlayPanel.Height));
        if (!Canvas.GetTop(OverlayPanel).Equals(top)) Canvas.SetTop(OverlayPanel, top);
    }

    private void OnDragPressed(object? sender, PointerPressedEventArgs args)
    {
        if (_model is null || !args.GetCurrentPoint(GameCanvas).Properties.IsLeftButtonPressed) return;
        ReleaseDrag();
        _dragPointer = args.Pointer;
        _pressPosition = args.GetPosition(GameCanvas);
        _initialOffset = new Point(Canvas.GetLeft(OverlayPanel), Canvas.GetTop(OverlayPanel));
        _initialModelX = _model.OffsetX;
        _initialModelY = _model.OffsetY;
        OverlayPanel.Focus();
        args.Pointer.Capture(OverlayPanel);
        args.Handled = true;
    }

    private void OnDragMoved(object? sender, PointerEventArgs args)
    {
        if (args.Pointer != _dragPointer || _model is not { } model) return;
        var delta = args.GetPosition(GameCanvas) - _pressPosition;
        var x = ClampX(_initialOffset.X + delta.X);
        var y = ClampY(_initialOffset.Y + delta.Y);
        model.OffsetX = SamePosition(x, _initialOffset.X) ? _initialModelX : ResolveX(model, x);
        model.OffsetY = SamePosition(y, _initialOffset.Y) ? _initialModelY : ResolveY(model, y);
        args.Handled = true;
    }

    private void OnDragReleased(object? sender, PointerReleasedEventArgs args)
    {
        if (args.Pointer != _dragPointer) return;
        ReleaseDrag();
        args.Handled = true;
    }

    private void OnDragCaptureLost(object? sender, PointerCaptureLostEventArgs args)
    {
        if (args.Pointer == _dragPointer) _dragPointer = null;
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs args)
    {
        if (_model is not { } model) return;
        var step = args.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 10 : 1;
        var delta = args.Key switch
        {
            Key.Left => new Vector(-step, 0),
            Key.Right => new Vector(step, 0),
            Key.Up => new Vector(0, -step),
            Key.Down => new Vector(0, step),
            _ => default
        };
        if (delta == default) return;
        var x = ClampX(Canvas.GetLeft(OverlayPanel) + delta.X);
        var y = ClampY(Canvas.GetTop(OverlayPanel) + delta.Y);
        if (!x.Equals(Canvas.GetLeft(OverlayPanel))) model.OffsetX = ResolveX(model, x);
        if (!y.Equals(Canvas.GetTop(OverlayPanel))) model.OffsetY = ResolveY(model, y);
        args.Handled = true;
    }

    private void ReleaseDrag()
    {
        var pointer = _dragPointer;
        _dragPointer = null;
        if (pointer is not null && ReferenceEquals(pointer.Captured, OverlayPanel)) pointer.Capture(null);
    }

    // A round trip in scaled preview coordinates can leave a floating-point remainder.
    private static bool SamePosition(double left, double right) => Math.Abs(left - right) < 1e-8;

    private double ResolveX(GameOverlaySettingsViewModel model, double left) =>
        SamePosition(left, ClampX(model.Applied.OffsetX)) ? model.Applied.OffsetX : left;

    private double? ResolveY(GameOverlaySettingsViewModel model, double top)
    {
        var saved = model.Applied.OffsetY;
        var original = saved ?? GameOverlaySettingsSnapshot.DefaultTop(GameHeight, OverlayPanel.Height);
        return SamePosition(top, ClampY(original)) ? saved : top;
    }
}
