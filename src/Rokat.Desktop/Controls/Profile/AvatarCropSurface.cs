using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Rokat.Client.Core.Transport;

namespace Rokat.Desktop.Controls.Profile;

/// <summary>Frames avatars or banners and translates direct manipulation into the same crop used by profile media.</summary>
public sealed class AvatarCropSurface : UserControl
{
    public static readonly StyledProperty<double> ZoomProperty = AvaloniaProperty.Register<AvatarCropSurface, double>(
        nameof(Zoom), 1,
        coerce: (_, value) => double.IsFinite(value) ? Math.Clamp(value, 1, 8) : 1);

    private readonly ProfileMediaView _media = new() { IsHitTestVisible = false };
    private readonly CropMask _mask = new() { IsHitTestVisible = false };
    private Size _imageSize;
    private Point? _previousPoint;

    public bool IsBanner
    {
        get;
        set
        {
            field = value;
            _mask.IsBanner = value;
            UpdateViewport();
        }
    }

    public bool IsSquare
    {
        get;
        set
        {
            field = value;
            _mask.IsSquare = value;
            UpdateViewport();
        }
    }

    public double Zoom
    {
        get => GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }

    public ProfileCropDto Crop { get; private set; } = new();

    public AvatarCropSurface()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.SizeAll);
        Content = new Grid { Background = Brushes.Transparent, Children = { _media, _mask } };
        SizeChanged += (_, _) => UpdateViewport();
    }

    public void Load(ProfileAvatarContent content, IImage preview, ProfileCropDto crop)
    {
        _imageSize = preview.Size;
        Crop = new ProfileCropDto(Math.Clamp(crop.X, 0, 1), Math.Clamp(crop.Y, 0, 1), Math.Clamp(crop.Scale, 1, 8));
        Zoom = Crop.Scale;
        _media.FallbackImage = preview;
        _media.Content = content;
        UpdateViewport();
        UpdateCrop();
    }

    public void Reset()
    {
        Crop = new ProfileCropDto();
        Zoom = 1;
        UpdateCrop();
    }

    public void Release()
    {
        _media.Content = null;
        _media.FallbackImage = null;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ZoomProperty) return;
        if (_imageSize is { Width: > 0, Height: > 0 } && _media.CropViewport is { Width: > 0 } viewport)
        {
            var fit = Math.Max(viewport.Width / _imageSize.Width, viewport.Height / _imageSize.Height);
            var oldWidth = viewport.Width / (fit * Crop.Scale);
            var oldHeight = viewport.Height / (fit * Crop.Scale);
            var width = viewport.Width / (fit * Zoom);
            var height = viewport.Height / (fit * Zoom);
            var centerX = (_imageSize.Width - oldWidth) * Crop.X + oldWidth / 2;
            var centerY = (_imageSize.Height - oldHeight) * Crop.Y + oldHeight / 2;
            Crop = Crop with
            {
                X = _imageSize.Width - width > .001
                    ? Math.Clamp((centerX - width / 2) / (_imageSize.Width - width), 0, 1)
                    : .5,
                Y = _imageSize.Height - height > .001
                    ? Math.Clamp((centerY - height / 2) / (_imageSize.Height - height), 0, 1)
                    : .5
            };
        }

        Crop = Crop with { Scale = Zoom };
        UpdateCrop();
    }

    private void UpdateViewport()
    {
        var width = IsBanner
            ? Math.Max(0, Math.Min(Bounds.Width - 32, (Bounds.Height - 32) * 3))
            : Math.Max(0, Math.Min(Bounds.Width, Bounds.Height) - 12);
        var height = IsBanner ? width / 3 : width;
        var viewport = new Rect((Bounds.Width - width) / 2, (Bounds.Height - height) / 2, width, height);
        _media.CropViewport = viewport;
        _mask.Viewport = viewport;
    }

    private void UpdateCrop()
    {
        _media.Crop = Crop;
    }

    private void MoveImage(Vector delta)
    {
        if (_imageSize.Width <= 0 || _imageSize.Height <= 0 ||
            _media.CropViewport is not { Width: > 0 } viewport) return;
        var fill = Math.Max(viewport.Width / _imageSize.Width, viewport.Height / _imageSize.Height) * Zoom;
        var overflowX = _imageSize.Width * fill - viewport.Width;
        var overflowY = _imageSize.Height * fill - viewport.Height;
        Crop = Crop with
        {
            X = overflowX > .01 ? Math.Clamp(Crop.X - delta.X / overflowX, 0, 1) : .5,
            Y = overflowY > .01 ? Math.Clamp(Crop.Y - delta.Y / overflowY, 0, 1) : .5
        };
        UpdateCrop();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        _previousPoint = e.GetPosition(this);
        _mask.ShowGuides = true;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_previousPoint is not { } previous) return;
        var current = e.GetPosition(this);
        MoveImage(current - previous);
        _previousPoint = current;
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_previousPoint is null) return;
        _previousPoint = null;
        _mask.ShowGuides = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _previousPoint = null;
        _mask.ShowGuides = false;
        base.OnPointerCaptureLost(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        SetCurrentValue(ZoomProperty, Zoom + e.Delta.Y * .15);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 20 : 4;
        Vector? delta = e.Key switch
        {
            Key.Left => new Vector(-step, 0),
            Key.Right => new Vector(step, 0),
            Key.Up => new Vector(0, -step),
            Key.Down => new Vector(0, step),
            _ => null
        };
        if (delta is null) return;
        MoveImage(delta.Value);
        e.Handled = true;
    }

    /// <summary>Dims the image outside the selected shape and shows composition guides while dragging a banner.</summary>
    private sealed class CropMask : Control
    {
        private static readonly IBrush Shade = new SolidColorBrush(Color.FromArgb(170, 12, 13, 16));
        private static readonly Pen Outline = new(Brushes.White, 3);
        public bool IsBanner { get; set; }
        public bool IsSquare { get; set; }

        public bool ShowGuides
        {
            get;
            set
            {
                field = value;
                InvalidateVisual();
            }
        }

        public Rect Viewport
        {
            get;
            set
            {
                field = value;
                InvalidateVisual();
            }
        }

        public override void Render(DrawingContext context)
        {
            if (Viewport.Width <= 0) return;
            Geometry aperture = IsBanner || IsSquare ? new RectangleGeometry(Viewport) : new EllipseGeometry(Viewport);
            var mask = new CombinedGeometry(GeometryCombineMode.Exclude,
                new RectangleGeometry(new Rect(Bounds.Size)), aperture);
            context.DrawGeometry(Shade, null, mask);
            context.DrawGeometry(null, Outline, aperture);
            if (!(IsBanner || IsSquare) || !ShowGuides) return;
            var guide = new Pen(new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)));
            for (var index = 1; index < 3; index++)
            {
                var x = Viewport.X + Viewport.Width * index / 3;
                var y = Viewport.Y + Viewport.Height * index / 3;
                context.DrawLine(guide, new Point(x, Viewport.Top), new Point(x, Viewport.Bottom));
                context.DrawLine(guide, new Point(Viewport.Left, y), new Point(Viewport.Right, y));
            }
        }
    }
}
