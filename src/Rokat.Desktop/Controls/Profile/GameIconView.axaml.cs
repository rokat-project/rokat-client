using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Rokat.GameActivity.Catalog;

namespace Rokat.Desktop.Controls.Profile;

/// <summary>Displays a bundled game icon, falling back to the standard game symbol.</summary>
public sealed partial class GameIconView : UserControl
{
    public static readonly StyledProperty<string?> GameIdProperty =
        AvaloniaProperty.Register<GameIconView, string?>(nameof(GameId));
    public static readonly StyledProperty<double> IconSizeProperty =
        AvaloniaProperty.Register<GameIconView, double>(nameof(IconSize), 21);
    public static readonly StyledProperty<IBrush?> FallbackBrushProperty =
        AvaloniaProperty.Register<GameIconView, IBrush?>(nameof(FallbackBrush));
    public static readonly DirectProperty<GameIconView, Bitmap?> IconProperty =
        AvaloniaProperty.RegisterDirect<GameIconView, Bitmap?>(nameof(Icon), view => view.Icon);
    public static readonly DirectProperty<GameIconView, bool> HasIconProperty =
        AvaloniaProperty.RegisterDirect<GameIconView, bool>(nameof(HasIcon), view => view.HasIcon);

    private readonly Func<string?, Stream?> _openIcon;
    private Bitmap? _icon;
    private bool _attached;

    public string? GameId { get => GetValue(GameIdProperty); set => SetValue(GameIdProperty, value); }
    public double IconSize { get => GetValue(IconSizeProperty); set => SetValue(IconSizeProperty, value); }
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
        if (hadIcon != HasIcon) RaisePropertyChanged(HasIconProperty, hadIcon, HasIcon);
        previous?.Dispose();
    }
}
