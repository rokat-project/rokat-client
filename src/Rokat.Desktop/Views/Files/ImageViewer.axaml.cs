using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Desktop.Infrastructure.Animation;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Infrastructure.Shell;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.Views.Files;

/// <summary>Shows images and releases pending requests and bitmaps when navigating or closing.</summary>
public partial class ImageViewer : UserControl
{
    private static readonly SemaphoreSlim ImageLoadSlots = new(1, 1);
    private static readonly BlurEffect LoadingBlur = new() { Radius = 12 };
    private readonly ViewModels.Files.ImageViewerViewModel _viewModel = new();
    private AttachmentImageReader? _read;
    private CancellationTokenSource? _request;
    private Bitmap? _bitmap;
    private ImagePreview.Lease? _imageLease;
    private ImagePreview.Lease? _previewLease;
    private WeakReference<Control>? _origin;
    private Guid? _originAttachment;
    private bool _closing;
    private long _revision;
    private double _zoom = 1;
    private bool _loading;
    private bool _failed;
    private IDisposable? _backgroundScope;

    private string _loadingLabel = string.Empty;
    private string _unavailableLabel = string.Empty;
    private bool _attached;

    public ImageViewer()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, OnViewerKeyDown, RoutingStrategies.Tunnel);
        ImageScroll.SizeChanged += (_, _) => UpdateImageSize();
        DataContext = _viewModel;
        UpdatePresentation();
    }

    public FileAttachmentDto? CurrentAttachment =>
        IsVisible && !_closing ? _viewModel.CurrentAttachment : null;

    public event EventHandler? Closed;
    public event EventHandler? Dismissing;

    public void SetDownloadProgress(ViewModels.Files.FileDownloadsViewModel downloads)
    {
        DownloadProgressHost.DataContext = DownloadNoticesHost.DataContext = downloads;
    }

    public void Open(IReadOnlyList<FileAttachmentDto> images, int index,
        AttachmentImageReader read,
        Func<FileAttachmentDto, CancellationToken, Task> download,
        Control? origin = null, ImagePreview.Lease? preview = null)
    {
        ArgumentNullException.ThrowIfNull(read);
        _viewModel.Open(images, index, download);
        ReleaseCurrent();
        _closing = false;
        IsHitTestVisible = IsEnabled = true;
        _read = read;
        _previewLease = preview;
        PreviewImage.Source = preview?.Image;
        _origin = origin is null ? null : new WeakReference<Control>(origin);
        _originAttachment = images[index].AttachmentId;
        IsVisible = true;
        _backgroundScope ??= ModalBackground.CoverWindow(this);
        Focus();
        BeginOpeningMotion();
        LoadCurrent();
        UpdateImageSize();
    }

    public void Dismiss()
    {
        if (!IsVisible || _closing) return;
        _ = DismissAsync();
    }

    private async Task DismissAsync()
    {
        var returnToOrigin = CurrentAttachment?.AttachmentId == _originAttachment;
        var revision = _revision;
        _closing = true;
        _request?.Cancel();
        IsHitTestVisible = IsEnabled = false;
        ReleaseBackground();
        Dismissing?.Invoke(this, EventArgs.Empty);
        await Task.WhenAll(
            DismissImageMotion(returnToOrigin),
            UiMotion.Animate(Backdrop, Backdrop.Opacity, null, 0, null, UiMotion.ExitDuration),
            UiMotion.Animate(ViewerTopBar, ViewerTopBar.Opacity, null, 0, null, UiMotion.ExitDuration),
            UiMotion.Animate(ViewerBottomBar, ViewerBottomBar.Opacity, null, 0, null, UiMotion.ExitDuration));
        if (_closing && revision == _revision) Close();
    }

    public void Close()
    {
        _closing = false;
        UiMotion.Stop(ImageStage);
        UiMotion.Stop(Backdrop);
        UiMotion.Stop(ViewerTopBar);
        UiMotion.Stop(ViewerBottomBar);
        ReleaseBackground();
        var wasOpen = IsVisible;
        _viewModel.Close();
        ReleaseCurrent();
        _read = null;
        DownloadProgressHost.DataContext = DownloadNoticesHost.DataContext = null;
        IsVisible = false;
        UpdatePresentation();
        if (wasOpen) Closed?.Invoke(this, EventArgs.Empty);
    }

    private void ReleaseBackground()
    {
        _backgroundScope?.Dispose();
        _backgroundScope = null;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        Strings.CultureMessenger.Unregister<Strings.CultureChangedMessage>(this);
        ClientCache.Shared.Clearing -= Close;
        Close();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Strings.CultureMessenger.Register<ImageViewer, Strings.CultureChangedMessage>(this,
            static (recipient, _) => recipient.OnCultureChanged());
        ClientCache.Shared.Clearing += Close;
        ApplyLocalizedText();
    }

    private void LoadCurrent()
    {
        _zoom = 1;
        _failed = false;
        var attachment = CurrentAttachment;
        if (attachment is null || attachment.IsUnavailable || _read is not { } read)
        {
            _failed = true;
            UpdatePresentation();
            return;
        }

        _loading = true;
        _request = new CancellationTokenSource();
        UpdatePresentation();
        _ = LoadAsync(attachment, read, _request, _revision);
    }

    private async Task LoadAsync(FileAttachmentDto attachment,
        AttachmentImageReader read,
        CancellationTokenSource request, long revision)
    {
        var cancellationToken = request.Token;
        ImagePreview.Lease? decoded = null;
        var entered = false;
        try
        {
            await ImageLoadSlots.WaitAsync(cancellationToken);
            entered = true;
            var displayFirst = AttachmentImageInfo.MayAnimate(attachment);
            decoded = await read(attachment, displayFirst, cancellationToken);
            if (displayFirst && decoded.Animation is null && !attachment.IsAnimated &&
                !AttachmentImageInfo.IsGif(attachment))
            {
                // Static WebP keeps the full-resolution viewer; an animation never opens an oversized original.
                decoded.Dispose();
                decoded = null;
                decoded = await read(attachment, false, cancellationToken);
            }

            if (request.IsCancellationRequested || revision != _revision || !IsVisible || _closing) return;
            var refresh = decoded.Refresh;
            _bitmap = decoded.Image;
            _imageLease = decoded;
            decoded = null;
            UiMotion.Prepare(FullImage);
            FullImage.Source = _bitmap;
            FullImage.Animation = _imageLease.Animation;
            _ = ReplacePreviewAsync(revision);
            UpdateImageSize();
            ImageScroll.Offset = default;
            _loading = false;
            UpdatePresentation();
            ImageLoadSlots.Release();
            entered = false;
            if (refresh is null) return;
            decoded = await refresh(cancellationToken);
            if (decoded is null || request.IsCancellationRequested || revision != _revision || !IsVisible ||
                _closing) return;
            if (ReferenceEquals(_bitmap, decoded.Image)) return;
            var previous = _imageLease;
            _bitmap = decoded.Image;
            _imageLease = decoded;
            decoded = null;
            FullImage.Source = _bitmap;
            FullImage.Animation = _imageLease.Animation;
            previous?.Dispose();
            UpdateImageSize();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (revision == _revision && !request.IsCancellationRequested)
            {
                FullImage.Source = PreviewImage.Source = null;
                FullImage.Animation = null;
                _imageLease?.Dispose();
                _imageLease = null;
                _previewLease?.Dispose();
                _previewLease = null;
                _bitmap = null;
                _failed = true;
            }
        }
        finally
        {
            decoded?.Dispose();
            if (entered) ImageLoadSlots.Release();
            if (revision == _revision)
            {
                _loading = false;
                if (_failed) FinishOpeningMotion();
                UpdatePresentation();
            }
        }
    }

    private void ReleaseCurrent()
    {
        _revision++;
        ResetImageMotion();
        UiMotion.Stop(FullImage);
        UiMotion.Stop(ImageStage);
        _request?.Cancel();
        _request?.Dispose();
        _request = null;
        FullImage.Source = null;
        FullImage.Animation = null;
        FullImage.Width = FullImage.Height = double.NaN;
        ImageStage.Width = ImageStage.Height = double.NaN;
        PreviewImage.Source = null;
        PreviewImage.Effect = null;
        TransitionImage.Effect = null;
        _previewLease?.Dispose();
        _previewLease = null;
        _imageLease?.Dispose();
        _imageLease = null;
        _bitmap = null;
        _loading = _failed = false;
    }

    private void Navigate(int direction)
    {
        if (!IsVisible || _closing || !_viewModel.TryNavigate(direction)) return;
        ReleaseCurrent();
        LoadCurrent();
    }

    private void ChangeZoom(double multiplier)
    {
        if (_bitmap is null) return;
        var next = Math.Clamp(_zoom * multiplier, 0.1, 16);
        if (Math.Abs(next - _zoom) < 0.001) return;
        var ratio = next / _zoom;
        var before = DisplayedImageRect();
        FinishOpeningMotion();
        var offset = ImageScroll.Offset;
        var viewport = ImageScroll.Viewport;
        _zoom = next;
        UpdateImageSize();
        ImageScroll.UpdateLayout();
        ImageScroll.Offset = new Vector(Math.Max(0, (offset.X + viewport.Width / 2) * ratio - viewport.Width / 2),
            Math.Max(0, (offset.Y + viewport.Height / 2) * ratio - viewport.Height / 2));
        ImageScroll.UpdateLayout();
        AnimateImageResize(before);
        UpdatePresentation();
    }

    private void Fit()
    {
        var before = DisplayedImageRect();
        FinishOpeningMotion();
        _zoom = 1;
        ImageScroll.Offset = default;
        UpdateImageSize();
        ImageScroll.UpdateLayout();
        AnimateImageResize(before);
        UpdatePresentation();
    }

    private void UpdateImageSize()
    {
        var image = _opening && _previewLease is not null ? _previewLease.Image : _bitmap ?? _previewLease?.Image;
        if (image is null) return;
        var pixels = image.PixelSize;
        var width = Math.Max(1, ImageScroll.Bounds.Width - 24);
        var height = Math.Max(1, ImageScroll.Bounds.Height - 24);
        var fit = Math.Min(width / pixels.Width, height / pixels.Height);
        FullImage.Width = pixels.Width * fit * _zoom;
        FullImage.Height = pixels.Height * fit * _zoom;
        ImageStage.Width = FullImage.Width;
        ImageStage.Height = FullImage.Height;
        ZoomText.Text = $"{fit * _zoom * 100:0}%";
    }

    private async Task ReplacePreviewAsync(long revision)
    {
        if (_openingCompletion is { } opening) await opening.Task;
        if (revision != _revision || _closing) return;
        if (PreviewImage.Source is null)
        {
            UiMotion.Stop(FullImage);
            return;
        }

        await UiMotion.Animate(FullImage, 0, UiMotion.Transform(), null, UiMotion.Transform(),
            TimeSpan.FromMilliseconds(100));
        if (revision != _revision || _closing) return;
        PreviewImage.Source = null;
        _previewLease?.Dispose();
        _previewLease = null;
    }

    private void UpdatePresentation()
    {
        if (_closing) return;
        var current = CurrentAttachment;
        PositionText.Text = current is null
            ? string.Empty
            : $"{_viewModel.Index + 1} / {_viewModel.ImageCount} · {AttachmentImageInfo.FormatSize(current.Size)}";
        UpdateStatusPresentation();
        PreviewImage.Effect = _loading && _bitmap is null && PreviewImage.Source is not null ? LoadingBlur : null;
        TransitionImage.Effect = PreviewImage.Effect;
        ZoomOutButton.IsEnabled = _bitmap is not null && _zoom > 0.1;
        ZoomInButton.IsEnabled = _bitmap is not null && _zoom < 16;
        FitButton.IsEnabled = _bitmap is not null;
        ZoomText.Text = _bitmap is null ? string.Empty : $"{FullImage.Width / _bitmap.PixelSize.Width * 100:0}%";
    }

    private void UpdateStatusPresentation()
    {
        if (_closing) return;
        StatusText.Text = _loading ? _loadingLabel : _failed ? _unavailableLabel : string.Empty;
        StatusText.IsVisible = _loading || _failed;
        LoadingPreview.IsVisible = _loading && !_failed && PreviewImage.Source is null && _bitmap is null;
        StatusPanel.IsVisible = _failed ||
                                (_loading && PreviewImage.Source is null && !LoadingPreview.IsVisible);
    }

    private void OnCultureChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) ApplyLocalizedText();
        else Dispatcher.UIThread.Post(ApplyLocalizedText);
    }

    private void ApplyLocalizedText()
    {
        if (!_attached) return;
        _loadingLabel = Strings.Get("UiImageLoading");
        _unavailableLabel = Strings.Get("ImageUnavailable");
        SetActionLabel(DownloadButton, Strings.Get("UiDownload"));
        SetActionLabel(CloseButton, Strings.Get("UiClose"));
        SetActionLabel(PreviousButton, ShortcutLabel(ShortcutAction.PreviousImage));
        SetActionLabel(NextButton, ShortcutLabel(ShortcutAction.NextImage));
        SetActionLabel(ZoomInButton, ShortcutLabel(ShortcutAction.ZoomInImage));
        SetActionLabel(ZoomOutButton, ShortcutLabel(ShortcutAction.ZoomOutImage));
        var fit = ShortcutLabel(ShortcutAction.FitImage);
        FitButton.Content = fit;
        SetActionLabel(FitButton, fit);
        UpdateStatusPresentation();

        static string ShortcutLabel(ShortcutAction action) => LocalizationService.Current.Render(ShortcutCatalog.All[action].Label);
    }

    private static void SetActionLabel(Button button, string label)
    {
        ToolTip.SetTip(button, label);
    }

    private void OnViewerKeyDown(object? sender, KeyEventArgs args)
    {
        if (!IsVisible || _closing) return;
        if (ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any))
        {
            Dismiss();
        }
        else if (ShortcutBindings.Matches(ShortcutAction.PreviousImage, args, ShortcutDefaultModifiers.Any))
        {
            Navigate(-1);
        }
        else if (ShortcutBindings.Matches(ShortcutAction.NextImage, args, ShortcutDefaultModifiers.Any))
        {
            Navigate(1);
        }
        else if (ShortcutBindings.Matches(ShortcutAction.ZoomInImage, args, ShortcutDefaultModifiers.Any))
            ChangeZoom(1.25);
        else if (ShortcutBindings.Matches(ShortcutAction.ZoomOutImage, args, ShortcutDefaultModifiers.Any))
            ChangeZoom(0.8);
        else if (ShortcutBindings.Matches(ShortcutAction.FitImage, args, ShortcutDefaultModifiers.Any)) Fit();
        else return;

        args.Handled = true;
    }

    private void OnImageWheelChanged(object? sender, PointerWheelEventArgs args)
    {
        if (!args.KeyModifiers.HasFlag(KeyModifiers.Control) || _bitmap is null) return;
        ChangeZoom(args.Delta.Y > 0 ? 1.25 : 0.8);
        args.Handled = true;
    }

    private void OnBackdropPressed(object? sender, PointerPressedEventArgs args)
    {
        if (!args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Dismiss();
        args.Handled = true;
    }

    private void OnImageBackgroundPressed(object? sender, PointerPressedEventArgs args)
    {
        if (!args.GetCurrentPoint(this).Properties.IsLeftButtonPressed || ReferenceEquals(args.Source, FullImage) ||
            ReferenceEquals(args.Source, PreviewImage)) return;
        if (args.Source is Visual visual &&
            visual.GetVisualAncestors().Any(item => item is Avalonia.Controls.Primitives.ScrollBar)) return;
        Dismiss();
        args.Handled = true;
    }

    private void OnDownloadClick(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(DownloadImageAsync());

    private async Task DownloadImageAsync()
    {
        if (!IsVisible || _closing) return;
        var token = _request?.Token ?? CancellationToken.None;
        await _viewModel.DownloadAsync(token);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs args)
    {
        Dismiss();
    }

    private void OnPreviousClick(object? sender, RoutedEventArgs args)
    {
        Navigate(-1);
    }

    private void OnNextClick(object? sender, RoutedEventArgs args)
    {
        Navigate(1);
    }

    private void OnZoomInClick(object? sender, RoutedEventArgs args)
    {
        ChangeZoom(1.25);
    }

    private void OnZoomOutClick(object? sender, RoutedEventArgs args)
    {
        ChangeZoom(0.8);
    }

    private void OnFitClick(object? sender, RoutedEventArgs args)
    {
        Fit();
    }
}
