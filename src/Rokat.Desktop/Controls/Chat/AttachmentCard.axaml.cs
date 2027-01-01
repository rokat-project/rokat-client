using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Lucide.Avalonia;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Files;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Loads visible thumbnails and retains their leases for the realized row so layout changes do not restart reads.</summary>
public partial class AttachmentCard : UserControl
{
    public static readonly RoutedEvent<RoutedEventArgs> PreviewGeometryChangingEvent =
        RoutedEvent.Register<AttachmentCard, RoutedEventArgs>(nameof(PreviewGeometryChanging),
            RoutingStrategies.Bubble);

    public event EventHandler<RoutedEventArgs> PreviewGeometryChanging
    {
        add => AddHandler(PreviewGeometryChangingEvent, value);
        remove => RemoveHandler(PreviewGeometryChangingEvent, value);
    }

    public static readonly StyledProperty<FileAttachmentDto?> AttachmentProperty =
        AvaloniaProperty.Register<AttachmentCard, FileAttachmentDto?>(nameof(Attachment));

    public static readonly StyledProperty<bool> IsCompactProperty =
        AvaloniaProperty.Register<AttachmentCard, bool>(nameof(IsCompact));

    public static readonly StyledProperty<bool> IsThumbnailProperty =
        AvaloniaProperty.Register<AttachmentCard, bool>(nameof(IsThumbnail));

    public static readonly StyledProperty<AttachmentPreviewLayouts?> PreviewLayoutsProperty =
        AvaloniaProperty.Register<AttachmentCard, AttachmentPreviewLayouts?>(nameof(PreviewLayouts));

    public static readonly StyledProperty<AttachmentImageReader?>
        ReadImageProperty =
            AvaloniaProperty
                .Register<AttachmentCard, AttachmentImageReader?>(
                    nameof(ReadImage));

    public static readonly StyledProperty<bool> IsAccessAllowedProperty =
        AvaloniaProperty.Register<AttachmentCard, bool>(nameof(IsAccessAllowed), true);

    public static readonly StyledProperty<Func<FileAttachmentDto, int?, Stream, CancellationToken, Task>?>
        ReadContentProperty =
            AvaloniaProperty.Register<AttachmentCard, Func<FileAttachmentDto, int?, Stream, CancellationToken, Task>?>(
                nameof(ReadContent));

    public static readonly StyledProperty<Func<FileAttachmentDto, CancellationToken, Task<Stream>>?> ReadVideoProperty =
        AvaloniaProperty.Register<AttachmentCard, Func<FileAttachmentDto, CancellationToken, Task<Stream>>?>(
            nameof(ReadVideo));

    public static readonly StyledProperty<Func<FileAttachmentDto, CancellationToken, Task<AudioPreview>>?> ReadAudioProperty =
        AvaloniaProperty.Register<AttachmentCard, Func<FileAttachmentDto, CancellationToken, Task<AudioPreview>>?>(
            nameof(ReadAudio));

    public static readonly StyledProperty<string> PreviewLabelProperty =
        AvaloniaProperty.Register<AttachmentCard, string>(nameof(PreviewLabel), "View image");

    public static readonly StyledProperty<string> DownloadLabelProperty =
        AvaloniaProperty.Register<AttachmentCard, string>(nameof(DownloadLabel), "Download");

    public static readonly StyledProperty<string> LoadingLabelProperty =
        AvaloniaProperty.Register<AttachmentCard, string>(nameof(LoadingLabel), "Loading image…");

    public static readonly StyledProperty<string> UnavailableLabelProperty =
        AvaloniaProperty.Register<AttachmentCard, string>(nameof(UnavailableLabel), "Attachment unavailable");

    public static readonly StyledProperty<string> PreviewUnavailableLabelProperty =
        AvaloniaProperty.Register<AttachmentCard, string>(nameof(PreviewUnavailableLabel), "Preview unavailable");

    private readonly ImagePreviewLoader _previewLoader;
    private bool _attached;
    private bool _inViewport;
    private bool _previewFailed;
    private readonly bool _initialized;
    private Size? _previewSize;
    private const double MaximumPreviewWidth = 640;
    private const double MaximumPreviewHeight = 360;
    private ImageViewportObserver? _viewport;
    private AttachmentPreviewViewport? _previewViewport;
    private Files.FileVideoPlayerView? _videoPlayer;
    private Files.FileContentCard? _contentPreview;

    public AttachmentCard()
    {
        _previewLoader = new ImagePreviewLoader(refreshed => _attached && IsAccessAllowed && (refreshed || _inViewport),
            ShowPreview, ClearPreview, OnPreviewFailed, UpdatePresentation);
        InitializeComponent();
        _initialized = true;
        UpdatePresentation();
    }

    public FileAttachmentDto? Attachment
    {
        get => GetValue(AttachmentProperty);
        set => SetValue(AttachmentProperty, value);
    }

    public bool IsCompact
    {
        get => GetValue(IsCompactProperty);
        set => SetValue(IsCompactProperty, value);
    }

    public bool IsThumbnail
    {
        get => GetValue(IsThumbnailProperty);
        set => SetValue(IsThumbnailProperty, value);
    }

    public AttachmentPreviewLayouts? PreviewLayouts
    {
        get => GetValue(PreviewLayoutsProperty);
        set => SetValue(PreviewLayoutsProperty, value);
    }

    public AttachmentImageReader? ReadImage
    {
        get => GetValue(ReadImageProperty);
        set => SetValue(ReadImageProperty, value);
    }

    public bool IsAccessAllowed
    {
        get => GetValue(IsAccessAllowedProperty);
        set => SetValue(IsAccessAllowedProperty, value);
    }

    public Func<FileAttachmentDto, int?, Stream, CancellationToken, Task>? ReadContent
    {
        get => GetValue(ReadContentProperty);
        set => SetValue(ReadContentProperty, value);
    }

    public Func<FileAttachmentDto, CancellationToken, Task<Stream>>? ReadVideo
    {
        get => GetValue(ReadVideoProperty);
        set => SetValue(ReadVideoProperty, value);
    }

    public Func<FileAttachmentDto, CancellationToken, Task<AudioPreview>>? ReadAudio
    {
        get => GetValue(ReadAudioProperty);
        set => SetValue(ReadAudioProperty, value);
    }

    public void StopVideo()
    {
        _videoPlayer?.StopPlayback();
        _contentPreview?.Clear();
    }

    public string PreviewLabel
    {
        get => GetValue(PreviewLabelProperty);
        set => SetValue(PreviewLabelProperty, value);
    }

    public string DownloadLabel
    {
        get => GetValue(DownloadLabelProperty);
        set => SetValue(DownloadLabelProperty, value);
    }

    public string LoadingLabel
    {
        get => GetValue(LoadingLabelProperty);
        set => SetValue(LoadingLabelProperty, value);
    }

    public string UnavailableLabel
    {
        get => GetValue(UnavailableLabelProperty);
        set => SetValue(UnavailableLabelProperty, value);
    }

    public string PreviewUnavailableLabel
    {
        get => GetValue(PreviewUnavailableLabelProperty);
        set => SetValue(PreviewUnavailableLabelProperty, value);
    }

    public event EventHandler<AttachmentActionEventArgs>? PreviewRequested;
    public event EventHandler<AttachmentActionEventArgs>? DownloadRequested;
    public Control PreviewSurface => PreviewButton;

    public ImagePreview.Lease? AcquirePreview()
    {
        return _previewLoader.Preview?.Acquire();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (IsThumbnail)
        {
            PreviewButton.Width = 48;
            PreviewButton.Height = 40;
            base.MeasureOverride(new Size(48, 40));
            return new Size(48, 40);
        }

        if (_initialized && _videoPlayer is { IsVisible: true } player)
        {
            player.Width = Math.Max(0,
                Math.Min(player.IsAudio ? Files.FileVideoPlayerView.CompactAudioWidth : IsCompact ? 280 : 480,
                    availableSize.Width));
            player.Height = player.IsAudio
                ? double.NaN
                : Math.Max(180, player.Width * 9 / 16 + Files.FileVideoPlayerView.InlineControlsHeight);
        }

        if (_initialized && PreviewButton.IsVisible)
        {
            if (_previewSize is { Width: > 0, Height: > 0 } size)
            {
                var scale = Math.Min(1, Math.Min(Math.Min(MaximumPreviewWidth, availableSize.Width) / size.Width,
                    (IsCompact ? 160 : MaximumPreviewHeight) / size.Height));
                PreviewButton.Width = size.Width * Math.Max(0, scale);
                PreviewButton.Height = size.Height * Math.Max(0, scale);
            }
            else
            {
                PreviewButton.Width = Math.Max(0, Math.Min(320, availableSize.Width));
                PreviewButton.Height = IsCompact ? 160 : 180;
            }
        }

        var measured = base.MeasureOverride(availableSize);
        if (IsCompact && double.IsFinite(availableSize.Width)) return new Size(availableSize.Width, measured.Height);
        return _initialized && !PreviewButton.IsVisible && !ContentHost.IsVisible &&
               double.IsFinite(availableSize.Width)
            ? new Size(Math.Min(MaxWidth, availableSize.Width), measured.Height)
            : measured;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (!_initialized) return;
        if (_videoPlayer is not null && change.Property == AttachmentProperty) _videoPlayer.ReadAudio = null;
        if (_videoPlayer is not null && (change.Property == AttachmentProperty || change.Property == ReadVideoProperty))
            _videoPlayer.OpenSource =
                Attachment is { } file && IsMedia(file) && ReadVideo is { } read
                    ? token => read(file, token)
                    : null;

        if (_videoPlayer is not null && (change.Property == AttachmentProperty || change.Property == ReadAudioProperty))
            BindAudioPreview(_videoPlayer);

        if (_videoPlayer is not null && (change.Property == AttachmentProperty || change.Property == ReadImageProperty))
            _videoPlayer.ReadPoster = Attachment is { } image &&
                                      !FileContentKinds.IsAudio(image.FileName, image.ContentType) &&
                                      FileContentKinds.IsVideo(image.FileName, image.ContentType) && ReadImage is { } load
                ? (size, token) => load(image, true, token, size)
                : null;
        if (change.Property == ReadVideoProperty || change.Property == ReadContentProperty ||
            change.Property == IsCompactProperty)
        {
            UpdatePresentation();
            InvalidateMeasure();
            return;
        }

        if (change.Property == AttachmentProperty || change.Property == ReadImageProperty ||
            change.Property == IsAccessAllowedProperty || change.Property == IsThumbnailProperty)
        {
            if (change.Property == AttachmentProperty) UpdatePreviewSize();
            if (change.Property == IsThumbnailProperty) InvalidateMeasure();
            ReleaseImage();
            _previewFailed = false;
            TryLoad();
        }
        else if (change.Property == PreviewLayoutsProperty)
        {
            UpdatePreviewSize();
        }
        else if (change.Property != PreviewLabelProperty && change.Property != DownloadLabelProperty &&
                 change.Property != LoadingLabelProperty && change.Property != UnavailableLabelProperty &&
                 change.Property != PreviewUnavailableLabelProperty)
        {
            return;
        }

        UpdatePresentation();
    }

    private void BindAudioPreview(Files.FileVideoPlayerView player) =>
        player.ReadAudio = Attachment is { } file && FileContentKinds.IsAudio(file.FileName, file.ContentType) &&
                           ReadAudio is { } read ? token => read(file, token) : null;

    private static bool IsMedia(FileAttachmentDto file)
    {
        return FileContentKinds.IsAudio(file.FileName, file.ContentType) ||
               FileContentKinds.IsVideo(file.FileName, file.ContentType);
    }

    private void UpdatePreviewSize()
    {
        var size = Attachment is { PreviewWidth: > 0, PreviewHeight: > 0 } file
            ? new Size(file.PreviewWidth.Value, file.PreviewHeight.Value)
            : PreviewLayouts?.Get(Attachment);
        if (_previewSize == size) return;
        _previewSize = size;
        InvalidateMeasure();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ClientCache.Shared.Clearing += OnCacheClearing;
        ClientCache.Shared.Cleared += OnCacheCleared;
        _attached = true;
        _previewViewport = new AttachmentPreviewViewport(PreviewButton, TryLoad);
        _viewport = new ImageViewportObserver(this, OnViewportChanged);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ClientCache.Shared.Clearing -= OnCacheClearing;
        ClientCache.Shared.Cleared -= OnCacheCleared;
        _attached = false;
        _inViewport = false;
        _previewViewport?.Dispose();
        _previewViewport = null;
        _viewport?.Dispose();
        _viewport = null;
        ReleaseImage();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnViewportChanged(bool visible)
    {
        if (_inViewport == visible) return;
        _inViewport = visible;
        if (!visible && _videoPlayer is { IsFullscreen: false } player) player.StopPlayback();
        if (!visible && _previewLoader.Preview is null && _previewLoader.IsLoading)
        {
            ReleaseImage();
            UpdatePresentation();
        }

        // Effective viewport can oscillate during virtual origin estimation and thumbnail resize.
        // Keep ready previews, including GIF sources and previews awaiting a background refresh.
        // AnimatedImageView stops offscreen playback independently without clearing its first frame.
        // The virtualizing panel bounds retained rows; detach, access loss and cache reset release leases.
        if (!visible) return;

        // A fresh viewport entry can retry an unavailable derivative without shrinking the placeholder.
        if (_previewFailed)
        {
            _previewFailed = false;
            UpdatePresentation();
        }

        TryLoad();
    }

    private bool ShowsImagePreview(FileAttachmentDto file) => IsThumbnail
        ? FileContentKinds.CanUseAsThumbnail(file.FileName, file.ContentType)
        : AttachmentImageInfo.IsImage(file) && !IsMedia(file);

    private void TryLoad()
    {
        if (ClientCache.Shared.IsClearing) return;
        if (!_attached || !_inViewport || !IsAccessAllowed || _previewFailed ||
            Attachment is not { IsUnavailable: false } attachment || !ShowsImagePreview(attachment) ||
            ReadImage is not { } read || AttachmentPreviewSize.From(PreviewButton) is not { } size) return;
        _previewLoader.Start(attachment, read, size);
    }

    private void OnCacheClearing()
    {
        ReleaseImage();
        UpdatePresentation();
    }

    private void OnCacheCleared()
    {
        TryLoad();
    }

    private void OnPreviewFailed()
    {
        RaiseEvent(new RoutedEventArgs(PreviewGeometryChangingEvent));
        _previewLoader.Clear();
        _previewFailed = true;
    }

    private void ShowPreview(FileAttachmentDto attachment, ImagePreview.Lease image, bool refreshed)
    {
        // Newly sent messages can precede server preview generation and contain no dimensions.
        // Resolve their temporary frame from the same preview pixels used by later history loads.
        if (attachment is not { PreviewWidth: > 0, PreviewHeight: > 0 } &&
            image.SourceSize is { Width: > 0, Height: > 0 } pixels)
        {
            var decodedSize = new Size(pixels.Width, pixels.Height);
            if (_previewSize != decodedSize)
            {
                if (!IsThumbnail) RaiseEvent(new RoutedEventArgs(PreviewGeometryChangingEvent));
                _previewSize = decodedSize;
                InvalidateMeasure();
            }
        }

        if (_previewSize is { } size) PreviewLayouts?.Remember(attachment, size);

        Thumbnail.Source = image.Image;
        Thumbnail.Animation = image.Animation;
        UiMotion.Stop(Thumbnail);
        Thumbnail.Opacity = 1;
    }

    private void ReleaseImage()
    {
        _previewLoader.Release();
        _previewFailed = false;
    }

    private void ClearPreview()
    {
        Thumbnail.Source = null;
        Thumbnail.Animation = null;
    }

    private void UpdatePresentation()
    {
        if (!_initialized) return;
        var attachment = Attachment;
        var canRead = IsAccessAllowed && attachment is { IsUnavailable: false };
        var audio = attachment is not null && FileContentKinds.IsAudio(attachment.FileName, attachment.ContentType);
        var video = !audio && attachment is not null &&
                    FileContentKinds.IsVideo(attachment.FileName, attachment.ContentType);
        var content = attachment is not null && FileContentKinds.HasContent(attachment.FileName);
        var image = canRead && attachment is not null && ShowsImagePreview(attachment);
        VideoHost.IsVisible = !IsThumbnail && (video || audio);
        if (VideoHost.IsVisible && _videoPlayer is null)
        {
            _videoPlayer = new Files.FileVideoPlayerView { Height = 280 };
            BindAudioPreview(_videoPlayer);
            _videoPlayer.DownloadRequested += (_, _) => RequestDownload();
            if (attachment is { } media && ReadVideo is { } read)
                _videoPlayer.OpenSource = token => read(media, token);
            if (video && attachment is { } poster && ReadImage is { } load)
                _videoPlayer.ReadPoster = (target, token) => load(poster, true, token, target);
            VideoHost.Content = _videoPlayer;
        }

        if (_videoPlayer is { } player)
        {
            player.IsVisible = VideoHost.IsVisible;
            player.IsAudio = audio;
            player.IsAccessAllowed = canRead;
            player.FileName = attachment?.FileName ?? string.Empty;
            player.FileSize = attachment?.Size ?? 0;
            if (!VideoHost.IsVisible) player.StopPlayback();
        }

        MaxWidth = IsThumbnail
            ? 48
            : IsCompact
                ? double.PositiveInfinity
                : content
                    ? double.PositiveInfinity
                    : audio
                        ? Files.FileVideoPlayerView.CompactAudioWidth
                        : video
                            ? 480
                            : image && _previewSize is { Width: > 0, Height: > 0 } size
                                ? Math.Max(200,
                                    Math.Min(MaximumPreviewWidth,
                                        Math.Min(size.Width, size.Width / size.Height * MaximumPreviewHeight)))
                                : 320;
        HorizontalAlignment = HorizontalAlignment.Left;
        PreviewButton.IsVisible = image;
        PreviewButton.IsEnabled = canRead && _previewLoader.Preview is not null;
        ContentHost.IsVisible = content && !IsThumbnail;
        if (ContentHost.IsVisible && _contentPreview is null)
        {
            _contentPreview = new Files.FileContentCard();
            _contentPreview.GeometryChanging += (_, _) => RaiseEvent(new RoutedEventArgs(PreviewGeometryChangingEvent));
            _contentPreview.DownloadRequested += (_, _) => RequestDownload();
            ContentHost.Content = _contentPreview;
        }

        if (_contentPreview is { } preview)
        {
            preview.IsCompact = IsCompact;
            preview.IsVisible = ContentHost.IsVisible;
            preview.Configure(ContentHost.IsVisible ? attachment : null, ReadContent, canRead, PreviewLayouts);
        }

        FileCard.IsVisible = !IsThumbnail && !image && !video && !audio && !content;
        ImageFooter.IsVisible = !IsThumbnail && (image || video);
        LoadingText.IsVisible = !IsThumbnail && image && _previewLoader.Preview is null;
        ImagePlaceholder.IsVisible = image && canRead && !_previewFailed &&
                                     _previewLoader is { IsLoading: true, Preview: null };
        if (ImagePlaceholder.IsVisible) LoadingText.IsVisible = false;
        LoadingText.Text = !canRead ? UnavailableLabel : _previewFailed ? PreviewUnavailableLabel : LoadingLabel;
        FileName.Text = ImageFileName.Text = attachment?.FileName ?? string.Empty;
        var availability = !canRead ? UnavailableLabel : _previewFailed ? PreviewUnavailableLabel : null;
        FileDetails.Text = attachment is null
            ? string.Empty
            : $"{AttachmentImageInfo.FormatSize(attachment.Size)}{(availability is null ? string.Empty : $" · {availability}")}";
        FileIcon.Kind = FileKind(attachment);
        DownloadButton.IsEnabled = ImageDownloadButton.IsEnabled = canRead;
        ToolTip.SetTip(FileName, attachment?.FileName);
        ToolTip.SetTip(PreviewButton, PreviewLabel);
        foreach (var button in new[] { DownloadButton, ImageDownloadButton })
        {
            ToolTip.SetTip(button, DownloadLabel);
        }
    }

    private static LucideIconKind FileKind(FileAttachmentDto? attachment)
    {
        if (attachment is null) return LucideIconKind.File;
        if (AttachmentImageInfo.IsImage(attachment)) return LucideIconKind.Image;
        if (attachment.ContentType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) == true)
            return LucideIconKind.Volume2;
        if (attachment.ContentType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true)
            return LucideIconKind.Camera;
        return Path.GetExtension(attachment.FileName).ToLowerInvariant() switch
        {
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" => LucideIconKind.FileArchive,
            ".txt" or ".md" or ".pdf" or ".doc" or ".docx" => LucideIconKind.FileText,
            _ => LucideIconKind.File
        };
    }

    private void OnPreviewClick(object? sender, RoutedEventArgs args)
    {
        if (IsAccessAllowed && Attachment is { IsUnavailable: false } attachment && _previewLoader.Preview is not null)
            PreviewRequested?.Invoke(this, new AttachmentActionEventArgs(attachment));
    }

    private void OnDownloadClick(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button { Name: "DownloadButton" or "ImageDownloadButton" }) return;
        RequestDownload();
    }

    private void RequestDownload()
    {
        if (IsAccessAllowed && Attachment is { IsUnavailable: false } attachment)
            DownloadRequested?.Invoke(this, new AttachmentActionEventArgs(attachment));
    }
}
