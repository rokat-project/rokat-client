using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Rokat.Client.Transport.Http;
using Rokat.Desktop.Controls.Loading;
using Rokat.Desktop.Localization;
using SkiaSharp;
using Svg.Skia;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Owns a user-requested external Markdown image, cancelling loads and releasing decoded resources when detached.</summary>
internal sealed partial class MarkdownImageCard : StackPanel
{
    private const int MaximumImageBytes = 8 * 1024 * 1024;

    private static readonly ConcurrencyLimiter ActiveLoads = new(new ConcurrencyLimiterOptions
    {
        PermitLimit = 2,
        QueueLimit = 16,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst
    });

    private static readonly HttpClient ImageClient = new(AppHttpResilience.CreateBufferedHandler(
            new HttpClientHandler { UseCookies = false }, TimeSpan.FromSeconds(20), MaximumImageBytes))
    { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient _imageClient;
    private readonly Uri _address;
    private readonly string _alternative;
    private readonly Button _load;
    private readonly Image _image;

    private readonly LoadingSkeleton _placeholder = new()
    { Kind = LoadingSkeletonKind.Image, Width = 240, Height = 160, IsVisible = false };

    private CancellationTokenSource? _request;
    private Bitmap? _source;
    private bool _failed;
    private long _attachmentRevision;

    [GeneratedRegex(@"(?:youtu\.be/|youtube\.com/watch\?[^\s]*v=|youtube\.com/embed/)([A-Za-z0-9_-]{11})",
        RegexOptions.CultureInvariant)]
    private static partial Regex YoutubeIdRegex();

    public MarkdownImageCard(Uri address, string alternative, HttpClient? imageClient = null)
    {
        _imageClient = imageClient ?? ImageClient;
        _address = address;
        _alternative = alternative;
        HorizontalAlignment = HorizontalAlignment.Left;
        Spacing = 4;
        Margin = new Thickness(0, 4);
        MaxWidth = 640;
        _load = new Button { Classes = { "quiet" }, HorizontalAlignment = HorizontalAlignment.Left };
        _load.Click += async (_, _) => await LoadAsync();
        _image = new Image
        {
            IsVisible = false,
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            MaxHeight = 400,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        _image.DoubleTapped += async (_, args) =>
        {
            args.Handled = true;
            if (TopLevel.GetTopLevel(this) is { } topLevel) await topLevel.Launcher.LaunchUriAsync(_address);
        };
        ToolTip.SetTip(_load, address.AbsoluteUri);
        ToolTip.SetTip(_image, string.IsNullOrEmpty(alternative) ? address.AbsoluteUri : alternative);
        Children.Add(_load);
        Children.Add(_placeholder);
        Children.Add(_image);
        RefreshLabel();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attachmentRevision++;
        Strings.CultureMessenger.Register<MarkdownImageCard, Strings.CultureChangedMessage>(this,
            static (recipient, _) => recipient.OnCultureChanged());
        RefreshLabel();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Strings.CultureMessenger.Unregister<Strings.CultureChangedMessage>(this);
        var revision = ++_attachmentRevision;
        // TextBlock rebuilds inline visual children while arranging. Such a detach immediately
        // reattaches this same card and must not cancel the user's load or discard its image.
        Dispatcher.UIThread.Post(() =>
        {
            if (revision == _attachmentRevision && TopLevel.GetTopLevel(this) is null) ReleaseImage();
        }, DispatcherPriority.Background);
        base.OnDetachedFromVisualTree(e);
    }

    private void ReleaseImage()
    {
        _request?.Cancel();
        _request = null;
        _placeholder.IsVisible = false;
        _image.Source = null;
        _source?.Dispose();
        _source = null;
        _image.IsVisible = false;
        _load.IsVisible = true;
        _load.IsEnabled = true;
    }

    private void OnCultureChanged()
    {
        RefreshLabel();
    }

    private void RefreshLabel()
    {
        var label = Strings.Get(_request is not null ? "UiImageLoading" :
            _failed ? "MarkdownImageUnavailable" : "MarkdownLoadImage");
        _load.Content = string.IsNullOrWhiteSpace(_alternative) ? label : $"{label}: {_alternative}";
    }

    private async Task LoadAsync()
    {
        if (_request is not null || _source is not null) return;
        using var request = new CancellationTokenSource();
        _request = request;
        _placeholder.IsVisible = true;
        _load.IsEnabled = false;
        RefreshLabel();
        Bitmap? loaded = null;
        try
        {
            using var lease = await ActiveLoads.AcquireAsync(1, request.Token);
            if (!lease.IsAcquired)
            {
                _failed = true;
                return;
            }

            var url = _address.AbsoluteUri;
            if (YoutubeIdRegex().Match(url) is { Success: true } youtube)
                url = $"https://img.youtube.com/vi/{youtube.Groups[1].Value}/hqdefault.jpg";
            loaded = await DownloadImageAsync(_imageClient, url, request.Token);
            if (request.IsCancellationRequested || _request != request)
            {
                loaded?.Dispose();
                return;
            }

            _source = loaded;
            _image.Source = loaded;
            _image.IsVisible = loaded is not null;
            _load.IsVisible = loaded is null;
            _failed = loaded is null;
        }
        catch (OperationCanceledException)
        {
            if (!request.IsCancellationRequested && _request == request) _failed = true;
            loaded?.Dispose();
        }
        catch (Exception)
        {
            // Malformed images must never escape an async UI event handler.
            if (_request == request) _failed = true;
            loaded?.Dispose();
        }
        finally
        {
            if (_request == request)
            {
                _request = null;
                _placeholder.IsVisible = false;
                _load.IsEnabled = true;
                RefreshLabel();
            }
        }
    }

    private static async Task<Bitmap?> DownloadImageAsync(HttpClient client, string url,
        CancellationToken cancellationToken)
    {
        var content =
            await AppHttpResilience.ReadBytesAsync(client, new Uri(url), MaximumImageBytes, cancellationToken);
        return await Task.Run(() => DecodeImage(content.Bytes, content.MediaType, url, cancellationToken),
            cancellationToken);
    }

    private static Bitmap? DecodeImage(byte[] bytes, string? mediaType, string url, CancellationToken cancellationToken)
    {
        var data = MarkdownImageLimits.PrepareImage(bytes, mediaType, url, MaximumImageBytes, out var isSvg);
        if (data is null) return null;
        cancellationToken.ThrowIfCancellationRequested();
        using var stream = new MemoryStream(data, false);
        if (!isSvg) return new Bitmap(stream);

        using var svg = new SKSvg();
        if (svg.Load(stream) is not { } picture) return null;
        var bounds = picture.CullRect;
        if (!float.IsFinite(bounds.Width) || !float.IsFinite(bounds.Height) || bounds.Width <= 0 ||
            bounds.Height <= 0) return null;
        var scale = Math.Min(1, (double)FilePreviewLimits.MaximumDimension / Math.Max(bounds.Width, bounds.Height));
        var width = Math.Max(1, (int)Math.Ceiling(bounds.Width * scale));
        var height = Math.Max(1, (int)Math.Ceiling(bounds.Height * scale));
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (surface is null) return null;
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.Scale((float)scale);
        surface.Canvas.Translate(-bounds.Left, -bounds.Top);
        surface.Canvas.DrawPicture(picture);
        cancellationToken.ThrowIfCancellationRequested();
        using var snapshot = surface.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100);
        if (encoded is null) return null;
        using var raster = encoded.AsStream();
        return new Bitmap(raster);
    }
}
