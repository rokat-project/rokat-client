using Avalonia;
using Avalonia.Controls;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Services.Images;
using Rokat.Desktop.ViewModels.Shell;

namespace Rokat.Desktop.Controls.News;

/// <summary>Shows a message attachment as its file name or an authorized inline preview.</summary>
public partial class NewsFeedAttachmentView : UserControl
{
    public static readonly StyledProperty<FileAttachmentDto?> AttachmentProperty =
        AvaloniaProperty.Register<NewsFeedAttachmentView, FileAttachmentDto?>(nameof(Attachment));

    public static readonly StyledProperty<AttachmentImageReader?> ReadPreviewProperty =
        AvaloniaProperty.Register<NewsFeedAttachmentView, AttachmentImageReader?>(nameof(ReadPreview));

    private readonly bool _initialized;
    private bool _attached;
    private bool _inViewport;
    private bool _failed;
    private NewsFeedAttachment? _observed;
    private readonly ImagePreviewLoader _previewLoader;
    private ImageViewportObserver? _viewport;
    private AttachmentPreviewViewport? _previewSizeViewport;

    public NewsFeedAttachmentView()
    {
        _previewLoader = new ImagePreviewLoader(_ => _attached && _inViewport,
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

    public AttachmentImageReader? ReadPreview
    {
        get => GetValue(ReadPreviewProperty);
        set => SetValue(ReadPreviewProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (!_initialized) return base.MeasureOverride(availableSize);
        var width = double.IsFinite(availableSize.Width)
            ? Math.Clamp(availableSize.Width, 1, 320)
            : 320;
        var height = width * 9 / 16;
        if (double.IsNaN(PreviewBorder.Width) || !PreviewBorder.Width.Equals(width)) PreviewBorder.Width = width;
        if (double.IsNaN(PreviewBorder.Height) || !PreviewBorder.Height.Equals(height)) PreviewBorder.Height = height;
        return base.MeasureOverride(availableSize);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        ObserveAttachment();
        _viewport = new ImageViewportObserver(this, OnViewportChanged);
        _previewSizeViewport = new AttachmentPreviewViewport(PreviewBorder, TryLoadPreview);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        ObserveAttachment();
        _inViewport = false;
        _viewport?.Dispose();
        _viewport = null;
        _previewSizeViewport?.Dispose();
        _previewSizeViewport = null;
        _previewLoader.Release();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DataContextProperty && _attached) ObserveAttachment();
        if (!_initialized || (change.Property != AttachmentProperty && change.Property != ReadPreviewProperty)) return;
        _previewLoader.Release();
        _failed = false;
        UpdatePresentation();
        TryLoadPreview();
    }

    private void ObserveAttachment()
    {
        if (_observed is not null) _observed.ValidationRequested -= Revalidate;
        _observed = _attached ? DataContext as NewsFeedAttachment : null;
        if (_observed is not null) _observed.ValidationRequested += Revalidate;
    }

    private void Revalidate()
    {
        if (!_attached || !_inViewport) return;
        _failed = false;
        UpdatePresentation();
        if (Attachment is { IsUnavailable: false } file && ReadPreview is { } read &&
            CanPreview(file) && AttachmentPreviewSize.From(PreviewBorder) is { } size)
            _previewLoader.Start(file, read, size, revalidate: true);
    }

    private void OnViewportChanged(bool visible)
    {
        if (_inViewport == visible) return;
        _inViewport = visible;
        if (!visible)
        {
            _previewLoader.Release();
            return;
        }

        TryLoadPreview();
    }

    private void TryLoadPreview()
    {
        if (!_attached || !_inViewport || _previewLoader.IsLoading || _previewLoader.Preview is not null || _failed ||
            Attachment is not { IsUnavailable: false } attachment || ReadPreview is not { } read ||
            !CanPreview(attachment) || AttachmentPreviewSize.From(PreviewBorder) is not { } size) return;

        _previewLoader.Start(attachment, read, size);
    }

    private void ShowPreview(FileAttachmentDto attachment, ImagePreview.Lease preview, bool refreshed)
    {
        PreviewImage.Source = preview.Image;
        PreviewImage.Animation = AttachmentImageInfo.IsGif(attachment) ? preview.Animation : null;
        _failed = false;
        UpdatePresentation();
    }

    private void ClearPreview()
    {
        PreviewImage.Source = null;
        PreviewImage.Animation = null;
    }

    private void OnPreviewFailed()
    {
        _failed = true;
        _previewLoader.Clear();
        UpdatePresentation();
    }

    private void UpdatePresentation()
    {
        if (!_initialized) return;
        var previewAvailable = Attachment is { IsUnavailable: false } attachment &&
                              ReadPreview is not null && CanPreview(attachment) &&
                              !_failed;
        PreviewBorder.IsVisible = previewAvailable;
        FileName.IsVisible = !previewAvailable;
        FileName.Text = Attachment?.FileName ?? string.Empty;
    }

    private static bool CanPreview(FileAttachmentDto attachment)
    {
        return AttachmentImageInfo.IsImage(attachment) || FileContentKinds.IsVideo(attachment.FileName,
            attachment.ContentType);
    }
}
