using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Desktop.Converters;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Files;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.Controls.Files;

/// <summary>Loads a bounded catalog thumbnail only for visible tiles and releases it whenever access or viewport changes.</summary>
public partial class FileCatalogTile : UserControl
{
    public static readonly StyledProperty<Func<CatalogFileDto, CancellationToken, Task<AudioPreview>>?> ReadAudioProperty =
        AvaloniaProperty.Register<FileCatalogTile, Func<CatalogFileDto, CancellationToken, Task<AudioPreview>>?>(
            nameof(ReadAudio));

    public Func<CatalogFileDto, CancellationToken, Task<AudioPreview>>? ReadAudio
    {
        get => GetValue(ReadAudioProperty);
        set => SetValue(ReadAudioProperty, value);
    }

    [GeneratedStyledProperty]
    public partial CatalogTileItem? Item { get; set; }

    [GeneratedStyledProperty]
    public partial AttachmentImageReader? ReadImage { get; set; }

    [GeneratedStyledProperty(DefaultValue = true)]
    public partial bool IsAccessAllowed { get; set; }

    [GeneratedStyledProperty]
    public partial long AccessRevision { get; set; }

    [GeneratedStyledProperty(DefaultValue = "Thumbnail unavailable")]
    public partial string UnavailableLabel { get; set; }

    private readonly ImagePreviewLoader _previewLoader;
    private bool _attached;
    private bool _visible;
    private bool _failed;
    private readonly bool _initialized;
    private ImageViewportObserver? _viewport;
    private AttachmentPreviewViewport? _previewViewport;

    public FileCatalogTile()
    {
        _previewLoader = new ImagePreviewLoader(_ => _attached && _visible && IsAccessAllowed,
            (_, image, refreshed) => ShowPreview(image, !refreshed && !image.WasResident),
            ClearPreview, OnPreviewFailed, UpdatePresentation);
        InitializeComponent();
        _initialized = true;
        UpdatePresentation();
    }

    public Control PreviewSurface => Thumbnail;

    public ImagePreview.Lease? AcquirePreview()
    {
        return _previewLoader.Preview?.Acquire();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (!_initialized) return;
        if (change.Property == AccessRevisionProperty)
        {
            // An unchanged tile can outlive the read token. Fence pending completions before
            // the old access token is cancelled, then retry only if the tile is still visible.
            if (_failed || _previewLoader.IsLoading)
            {
                Release();
                Dispatcher.UIThread.Post(TryLoad, DispatcherPriority.Loaded);
            }
            return;
        }

        if (change.Property == ItemProperty || change.Property == ReadImageProperty ||
            change.Property == IsAccessAllowedProperty)
        {
            Release();
            _failed = false;
            TryLoad();
        }
        else if (change.Property != UnavailableLabelProperty)
        {
            return;
        }

        UpdatePresentation();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ClientCache.Shared.Clearing += OnCacheClearing;
        ClientCache.Shared.Cleared += OnCacheCleared;
        _attached = true;
        Strings.CultureMessenger.Register<FileCatalogTile, Strings.CultureChangedMessage>(this,
            static (recipient, _) => recipient.OnCultureChanged());
        _previewViewport = new AttachmentPreviewViewport(ThumbnailFrame, TryLoad);
        _viewport = new ImageViewportObserver(this, OnViewportChanged);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ClientCache.Shared.Clearing -= OnCacheClearing;
        ClientCache.Shared.Cleared -= OnCacheCleared;
        Strings.CultureMessenger.Unregister<Strings.CultureChangedMessage>(this);
        _previewViewport?.Dispose();
        _previewViewport = null;
        _viewport?.Dispose();
        _viewport = null;
        _attached = _visible = false;
        Release();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnCultureChanged()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_attached) UpdatePresentation();
        });
    }

    private void OnViewportChanged(bool visible)
    {
        if (!_attached) return;
        if (_visible == visible)
        {
            if (visible) TryLoad();
            return;
        }

        _visible = visible;
        if (visible) TryLoad();
        else Release();
    }

    private void TryLoad()
    {
        if (ClientCache.Shared.IsClearing) return;
        if (!_attached || !_visible || !IsAccessAllowed || _failed ||
            Item?.Image is not { } image || ReadImage is not { } read ||
            AttachmentPreviewSize.From(ThumbnailFrame) is not { } size) return;
        _previewLoader.Start(image, read, size);
    }

    private void OnCacheClearing()
    {
        Release();
    }

    private void OnCacheCleared()
    {
        TryLoad();
    }

    private void OnPreviewFailed()
    {
        _previewLoader.Clear();
        _failed = true;
    }

    private void ShowPreview(ImagePreview.Lease image, bool animate)
    {
        Thumbnail.Source = image.Image;
        Thumbnail.Animation = image.Animation;
        if (animate)
        {
            UiMotion.Reveal(Thumbnail, MotionEffect.Fade);
        }
        else
        {
            UiMotion.Stop(Thumbnail);
            Thumbnail.Opacity = 1;
        }
    }

    private void Release()
    {
        _previewLoader.Release();
        _failed = false;
        UpdatePresentation();
    }

    private void ClearPreview()
    {
        Thumbnail.Animation = null;
        Thumbnail.Source = null;
    }

    private void UpdatePresentation()
    {
        if (!_initialized) return;
        ItemName.FullName = Item?.Name ?? string.Empty;
        Avalonia.Automation.AutomationProperties.SetName(this, ItemName.FullName);

        ToolTip.SetTip(this, _failed ? $"{Item?.Name}\n{UnavailableLabel}" : Item?.Name);
        var hasThumbnail = Item is { IsImage: true } or { IsVideo: true };
        var audio = Item?.IsAudio == true;
        AudioInfo.IsVisible = audio;
        IconArea.IsVisible = ItemName.IsVisible = !audio;
        IconArea.Width = hasThumbnail ? 64 : 28;
        MediaFrame.IsVisible = hasThumbnail;
        ItemIcon.IsVisible = _previewLoader.Preview is null;
        ItemIcon.Kind = CatalogTileIconConverter.GetIcon(Item);
    }
}
