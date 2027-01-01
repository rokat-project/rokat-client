using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Services.Files;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.Controls.Files;

/// <summary>Displays locally read audio tags for a visible catalog item in either layout.</summary>
public sealed partial class AudioCatalogInfo : UserControl
{
    public static readonly StyledProperty<CatalogTileItem?> ItemProperty =
        AvaloniaProperty.Register<AudioCatalogInfo, CatalogTileItem?>(nameof(Item));
    public static readonly StyledProperty<Func<CatalogFileDto, CancellationToken, Task<AudioPreview>>?> ReadAudioProperty =
        AvaloniaProperty.Register<AudioCatalogInfo, Func<CatalogFileDto, CancellationToken, Task<AudioPreview>>?>(
            nameof(ReadAudio));
    public static readonly StyledProperty<bool> IsAccessAllowedProperty =
        AvaloniaProperty.Register<AudioCatalogInfo, bool>(nameof(IsAccessAllowed), true);
    public static readonly StyledProperty<long> AccessRevisionProperty =
        AvaloniaProperty.Register<AudioCatalogInfo, long>(nameof(AccessRevision));
    public static readonly StyledProperty<bool> IsCompactProperty =
        AvaloniaProperty.Register<AudioCatalogInfo, bool>(nameof(IsCompact));

    private readonly AudioPreviewLoader _loader;
    private ImageViewportObserver? _viewport;
    private Func<CancellationToken, Task<AudioPreview>>? _read;
    private bool _attached, _visible, _initialized;

    public CatalogTileItem? Item
    {
        get => GetValue(ItemProperty);
        set => SetValue(ItemProperty, value);
    }

    public Func<CatalogFileDto, CancellationToken, Task<AudioPreview>>? ReadAudio
    {
        get => GetValue(ReadAudioProperty);
        set => SetValue(ReadAudioProperty, value);
    }

    public bool IsAccessAllowed
    {
        get => GetValue(IsAccessAllowedProperty);
        set => SetValue(IsAccessAllowedProperty, value);
    }

    public long AccessRevision
    {
        get => GetValue(AccessRevisionProperty);
        set => SetValue(AccessRevisionProperty, value);
    }

    public bool IsCompact
    {
        get => GetValue(IsCompactProperty);
        set => SetValue(IsCompactProperty, value);
    }

    public AudioCatalogInfo()
    {
        _loader = new AudioPreviewLoader(ShowPreview);
        InitializeComponent();
        _initialized = true;
        UpdateItem();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (!_initialized) return;
        if (change.Property == ItemProperty || change.Property == ReadAudioProperty ||
            change.Property == IsAccessAllowedProperty || change.Property == AccessRevisionProperty)
        {
            ResetRead();
            UpdateItem();
            UpdateViewport();
        }
        else if (change.Property == IsCompactProperty)
        {
            UpdateSize();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        UpdateViewport();
    }

    private void UpdateViewport()
    {
        if (!_attached || !IsAccessAllowed || Item?.IsAudio != true || ReadAudio is null)
        {
            _viewport?.Dispose();
            _viewport = null;
            _visible = false;
            return;
        }

        _viewport ??= new ImageViewportObserver(this, visible =>
        {
            _visible = visible;
            if (visible) TryLoad();
            else ResetRead();
        });
        TryLoad();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = _visible = false;
        _viewport?.Dispose();
        _viewport = null;
        ResetRead();
        base.OnDetachedFromVisualTree(e);
    }

    private void TryLoad()
    {
        if (!_attached || !_visible || !IsAccessAllowed || Item is not { IsAudio: true, File: { } file } ||
            ReadAudio is not { } read) return;
        _read ??= token => read(file, token);
        _loader.Update(_read);
    }

    private void ResetRead()
    {
        _loader.Update(null);
        _read = null;
    }

    private void UpdateItem()
    {
        var name = Item?.Name ?? string.Empty;
        OriginalName.FullName = name;
        ToolTip.SetTip(TrackTitle, name);
        TrackArtist.IsVisible = false;
        TrackArtist.Text = null;
        AutomationProperties.SetName(this, name);
        ToolTip.SetTip(this, name);
        UpdateSize();
    }

    private void UpdateSize()
    {
        var size = IsCompact ? 40 : 56;
        ArtArea.Width = ArtArea.Height = size;
        OriginalName.MaxLines = TrackTitle.MaxLines = IsCompact || TrackArtist.IsVisible ? 1 : 2;
    }

    private void ShowPreview(AudioPreview? preview)
    {
        if (!_initialized) return;
        Artwork.Source = preview?.Cover;
        ArtFrame.IsVisible = preview?.Cover is not null;
        FallbackIcon.IsVisible = preview?.Cover is null;
        TrackTitle.Text = preview?.Title;
        TrackTitle.IsVisible = !string.IsNullOrWhiteSpace(preview?.Title);
        OriginalName.IsVisible = !TrackTitle.IsVisible;
        TrackArtist.Text = preview?.Artist;
        TrackArtist.IsVisible = !string.IsNullOrWhiteSpace(preview?.Artist);
        UpdateSize();
    }
}
