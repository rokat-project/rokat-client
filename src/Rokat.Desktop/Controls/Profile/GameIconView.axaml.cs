using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Rokat.GameActivity.Catalog;

namespace Rokat.Desktop.Controls.Profile;

/// <summary>Displays a bundled game icon, falling back to the standard game symbol.</summary>
public sealed partial class GameIconView : UserControl
{
    public static readonly StyledProperty<string?> GameIdProperty =
        AvaloniaProperty.Register<GameIconView, string?>(nameof(GameId));
    public static readonly StyledProperty<double> IconSizeProperty =
        AvaloniaProperty.Register<GameIconView, double>(nameof(IconSize), 21);
    public static readonly StyledProperty<int> MaxIconPixelsProperty =
        AvaloniaProperty.Register<GameIconView, int>(nameof(MaxIconPixels));
    public static readonly StyledProperty<IBrush?> FallbackBrushProperty =
        AvaloniaProperty.Register<GameIconView, IBrush?>(nameof(FallbackBrush));
    public static readonly DirectProperty<GameIconView, Bitmap?> IconProperty =
        AvaloniaProperty.RegisterDirect<GameIconView, Bitmap?>(nameof(Icon), view => view.Icon);
    public static readonly DirectProperty<GameIconView, bool> HasIconProperty =
        AvaloniaProperty.RegisterDirect<GameIconView, bool>(nameof(HasIcon), view => view.HasIcon);

    private readonly Func<string?, Stream?> _openIcon;
    private Bitmap? _icon;
    private TopLevel? _topLevel;
    private LayoutTransformControl? _scaleHost;
    private ScaleTransform? _layoutScale;
    private bool _attached;

    public string? GameId { get => GetValue(GameIdProperty); set => SetValue(GameIdProperty, value); }
    public double IconSize { get => GetValue(IconSizeProperty); set => SetValue(IconSizeProperty, value); }
    public int MaxIconPixels { get => GetValue(MaxIconPixelsProperty); set => SetValue(MaxIconPixelsProperty, value); }
    public IBrush? FallbackBrush { get => GetValue(FallbackBrushProperty); set => SetValue(FallbackBrushProperty, value); }
    public Bitmap? Icon => _icon;
    public bool HasIcon => _icon is not null;

    public GameIconView() : this(GameCatalogStore.OpenIcon) { }

    internal GameIconView(Func<string?, Stream?> openIcon)
    {
        _openIcon = openIcon;
        InitializeComponent();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == GameIdProperty && _attached) LoadIcon();
        if (change.Property == MaxIconPixelsProperty && _attached) UpdateScaleTracking();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        LoadIcon();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        SetIcon(null);
        base.OnDetachedFromVisualTree(e);
    }

    private void LoadIcon()
    {
        using var stream = _openIcon(GameId);
        Bitmap? icon;
        try
        {
            icon = stream is null ? null : new Bitmap(stream);
        }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidDataException or NotSupportedException)
        {
            icon = null;
        }
        SetIcon(icon);
    }

    private void SetIcon(Bitmap? value)
    {
        var previous = _icon;
        var hadIcon = HasIcon;
        SetAndRaise(IconProperty, ref _icon, value);
        if (hadIcon != HasIcon)
        {
            RaisePropertyChanged(HasIconProperty, hadIcon, HasIcon);
            UpdateScaleTracking();
        }
        else if (HasIcon && MaxIconPixels > 0) UpdateIconSize();
        previous?.Dispose();
    }

    private void UpdateScaleTracking()
    {
        if (_topLevel is not null) _topLevel.ScalingChanged -= UpdateIconSize;
        if (_scaleHost is not null) _scaleHost.PropertyChanged -= OnScaleHostChanged;
        var track = HasIcon && MaxIconPixels > 0;
        _topLevel = track ? TopLevel.GetTopLevel(this) : null;
        _scaleHost = track ? this.FindAncestorOfType<LayoutTransformControl>() : null;
        if (_topLevel is not null) _topLevel.ScalingChanged += UpdateIconSize;
        if (_scaleHost is not null) _scaleHost.PropertyChanged += OnScaleHostChanged;
        ObserveLayoutScale();
    }

    private void OnScaleHostChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        // A flyout can replace its inherited transform while the profile is open.
        if (change.Property == LayoutTransformControl.LayoutTransformProperty) ObserveLayoutScale();
    }

    private void ObserveLayoutScale()
    {
        if (_layoutScale is not null) _layoutScale.Changed -= UpdateIconSize;
        _layoutScale = _scaleHost?.LayoutTransform as ScaleTransform;
        if (_layoutScale is not null) _layoutScale.Changed += UpdateIconSize;
        UpdateIconSize();
    }

    private void UpdateIconSize(object? sender = null, EventArgs? args = null)
    {
        if (MaxIconPixels <= 0 || Icon is null)
        {
            IconFrame.MaxWidth = IconFrame.MaxHeight = double.PositiveInfinity;
            return;
        }

        // Rokat's automatic window zoom and the monitor DPI both scale the bitmap.
        var dpi = _topLevel?.RenderScaling ?? 1;
        IconFrame.MaxWidth = Math.Min(MaxIconPixels, Icon.PixelSize.Width) / (dpi * (_layoutScale?.ScaleX ?? 1));
        IconFrame.MaxHeight = Math.Min(MaxIconPixels, Icon.PixelSize.Height) / (dpi * (_layoutScale?.ScaleY ?? 1));
    }
}
