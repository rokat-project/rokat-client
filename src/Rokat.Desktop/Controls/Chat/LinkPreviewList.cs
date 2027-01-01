using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Controls.Loading;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Loads visible message link cards through the server and owns their cancellable image resources.</summary>
public sealed class LinkPreviewList : StackPanel
{
    public static readonly RoutedEvent<RoutedEventArgs> PreviewGeometryChangingEvent =
        RoutedEvent.Register<LinkPreviewList, RoutedEventArgs>(nameof(PreviewGeometryChanging),
            RoutingStrategies.Bubble);

    public event EventHandler<RoutedEventArgs> PreviewGeometryChanging
    {
        add => AddHandler(PreviewGeometryChangingEvent, value);
        remove => RemoveHandler(PreviewGeometryChangingEvent, value);
    }

    public static readonly StyledProperty<MessageDto?> MessageProperty =
        AvaloniaProperty.Register<LinkPreviewList, MessageDto?>(nameof(Message));

    public static readonly StyledProperty<bool> IsAccessAllowedProperty =
        AvaloniaProperty.Register<LinkPreviewList, bool>(nameof(IsAccessAllowed));

    public static readonly StyledProperty<ILinkPreviewSource?> SourceProperty =
        AvaloniaProperty.Register<LinkPreviewList, ILinkPreviewSource?>(nameof(Source));

    private readonly List<Bitmap> _images = [];
    private CancellationTokenSource? _load;
    private ImageViewportObserver? _viewport;
    private MessageDto? _snapshot;
    private string? _previewUrlContent;
    private Uri? _previewUrl;
    private bool _previewUrlResolved;
    private bool _attached;
    private bool _inViewport;
    private bool _syncingViewport;
    private bool _completed;
    private long _revision;

    private static readonly MarkdownPipeline LinkPipeline =
        new MarkdownPipelineBuilder().DisableHtml().UseAutoLinks().Build();

    public LinkPreviewList()
    {
        Spacing = 8;
        MaxWidth = 420;
        HorizontalAlignment = HorizontalAlignment.Left;
    }

    public MessageDto? Message
    {
        get => GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    public bool IsAccessAllowed
    {
        get => GetValue(IsAccessAllowedProperty);
        set => SetValue(IsAccessAllowedProperty, value);
    }

    public ILinkPreviewSource? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _viewport?.Dispose();
        _viewport = null;
        _inViewport = false;
        Reset();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MessageProperty)
        {
            if (!SameContent(_snapshot, Message))
            {
                Reset();
                InvalidatePreviewUrl();
            }

            _snapshot = Message;
            Refresh();
        }
        else if (change.Property == IsAccessAllowedProperty || change.Property == IsVisibleProperty)
        {
            if (!IsAccessAllowed) Reset();
            Refresh();
        }
        else if (change.Property == SourceProperty)
        {
            Reset();
            Refresh();
        }
    }

    private static bool SameContent(MessageDto? left, MessageDto? right)
    {
        return left?.MessageId == right?.MessageId && left?.ChannelId == right?.ChannelId &&
               left?.Content == right?.Content && left?.IsDeleted == right?.IsDeleted && left?.Kind == right?.Kind;
    }

    private void Refresh()
    {
        SyncViewport();
        if (IsVisible && IsAccessAllowed && Source is not null && Children.Count == 0 &&
            PreviewUrl() is { } url)
            Children.Add(CreateCard(new LinkPreviewDto(url.AbsoluteUri, null, url.IdnHost,
                null, false), url, true).Card);
        if (!_inViewport || !IsVisible || !IsAccessAllowed)
        {
            CancelLoad();
            return;
        }

        if (_completed || _load is not null || Source is not { } reader ||
            Message is not { IsDeleted: false, Kind: MessageKind.Text, Sequence: > 0, Content: { } content } message ||
            !content.Contains("http", StringComparison.OrdinalIgnoreCase)) return;
        if (Children.Count == 0) return;
        var source = new CancellationTokenSource();
        _load = source;
        _ = LoadAsync(reader, message, source, ++_revision);
    }

    private void SyncViewport()
    {
        if (_syncingViewport) return;
        _syncingViewport = true;
        try
        {
            var shouldObserve = _attached && IsVisible && IsAccessAllowed && Source is not null &&
                                PreviewUrl() is not null;
            if (!shouldObserve)
            {
                _viewport?.Dispose();
                _viewport = null;
                _inViewport = false;
                return;
            }

            if (_viewport is not null) return;
            // Observe the message body as well as the reserved preview frame.
            _viewport = new ImageViewportObserver(this.GetVisualParent() as Control ?? this, visible =>
            {
                if (_inViewport == visible) return;
                _inViewport = visible;
                // Construction reports initial visibility synchronously; the outer refresh continues it.
                if (!_syncingViewport) Refresh();
            });
        }
        finally
        {
            _syncingViewport = false;
        }
    }

    private async Task LoadAsync(ILinkPreviewSource reader, MessageDto message, CancellationTokenSource source,
        long revision)
    {
        var token = source.Token;

        try
        {
            var previews = await reader.ReadLinkPreviewsAsync(message, token);
            if (!Current()) return;
            ClearCards();
            for (var index = 0; index < Math.Min(previews.Count, LinkPreviewLimits.MaximumPreviews); index++)
            {
                var preview = previews[index];
                if (!SafeMarkdownRenderer.IsSafeLink(preview.Url, out var uri) ||
                    uri is not { Scheme: "http" or "https" }) continue;
                var (card, image) = CreateCard(preview, uri);
                GeometryChanging();
                Children.Add(card);
                if (!preview.HasImage) continue;
                Bitmap? bitmap = null;
                try
                {
                    var bytes = await reader.ReadLinkPreviewImageAsync(message, index, preview.Url, token);
                    if (!Current()) return;
                    if (bytes is null || bytes.Length == 0 ||
                        bytes.Length > LinkPreviewLimits.MaximumImageBytes) continue;
                    bitmap = await Task.Run(() =>
                    {
                        using var stream = new MemoryStream(bytes, false);
                        return Bitmap.DecodeToWidth(stream, 800);
                    }, token);
                    if (!Current()) return;
                    GeometryChanging();
                    _images.Add(bitmap);
                    image.Source = bitmap;
                    image.IsVisible = true;
                    bitmap = null;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException &&
                                                  exception is not OperationCanceledException)
                {
                    // A missing or invalid image keeps the useful text card.
                }
                finally
                {
                    LoadingState.SetIsLoading(image, false);
                    bitmap?.Dispose();
                }
            }

            if (Current())
            {
                ShowFallback();
                _completed = true;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            if (Current())
            {
                ClearCards();
                ShowFallback();
                _completed = true;
            }
        }
        finally
        {
            if (ReferenceEquals(_load, source)) _load = null;
            source.Dispose();
        }
        return;

        bool Current()
        {
            return revision == _revision && !token.IsCancellationRequested && _inViewport &&
                   IsAccessAllowed && SameContent(message, Message);
        }
    }

    private (Button Card, Image Image) CreateCard(LinkPreviewDto preview, Uri uri, bool loading = false)
    {
        var reserveLines = loading || preview.HasImage;
        var body = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            MinHeight = reserveLines ? 120 : 0
        };
        var text = new StackPanel { Spacing = 8 };
        body.Children.Add(text);
        var siteName = preview.SiteName?.Trim();

        var site = string.IsNullOrWhiteSpace(siteName) ||
                   string.Equals(NormalizeDomain(siteName), NormalizeDomain(uri.IdnHost),
                       StringComparison.OrdinalIgnoreCase)
            ? uri.IdnHost
            : $"{siteName} · {uri.IdnHost}";
        text.Children.Add(Text(site, "RokatChatSmallFontSize", "RokatMutedBrush", 1, reserveLines));
        if (loading)
        {
            text.Children.Add(new LoadingSkeleton { Kind = LoadingSkeletonKind.Text, Rows = 3, Height = 128 });
        }
        else
        {
            var title = string.IsNullOrWhiteSpace(preview.Title) ? uri.IdnHost : preview.Title;
            var heading = Text(title, "RokatChatFontSize", "RokatAccentTextBrush", 2, reserveLines);
            heading.FontWeight = FontWeight.SemiBold;
            text.Children.Add(heading);
            if (reserveLines || !string.IsNullOrWhiteSpace(preview.Description))
                text.Children.Add(Text(preview.Description ?? string.Empty, "RokatChatFontSize", "RokatTextBrush", 3, reserveLines));
        }

        // Loading and image previews reserve a frame so decoding cannot move the next message.
        // Text-only previews use their content height.
        var image = new Image
        {
            Width = 120,
            Height = 120,
            Stretch = Stretch.Uniform,
            IsVisible = preview.HasImage,
            VerticalAlignment = VerticalAlignment.Top
        };
        Grid.SetColumn(image, 1);
        LoadingState.SetKind(image, LoadingSkeletonKind.Image);
        LoadingState.SetIsLoading(image, preview.HasImage);
        if (!preview.HasImage) Grid.SetColumnSpan(text, 2);
        body.Children.Add(image);
        var card = new Button
        {
            Content = body,
            Padding = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        card.Bind(TemplatedControl.BackgroundProperty, card.GetResourceObservable("RokatSurfaceBrush"));
        card.Bind(TemplatedControl.BorderBrushProperty, card.GetResourceObservable("RokatBorderBrush"));
        card.Bind(TemplatedControl.BorderThicknessProperty, card.GetResourceObservable("RokatControlBorderThickness"));
        card.Bind(TemplatedControl.CornerRadiusProperty, card.GetResourceObservable("ControlCornerRadius"));
        ToolTip.SetTip(card, uri.AbsoluteUri);
        card.Click += async (_, _) =>
        {
            if (IsAccessAllowed && SafeMarkdownRenderer.IsSafeLink(uri.AbsoluteUri, out var safe) &&
                safe is { Scheme: "http" or "https" } && TopLevel.GetTopLevel(this) is { } topLevel)
                await topLevel.Launcher.LaunchUriAsync(safe);
        };
        return (card, image);

        static string NormalizeDomain(string value)
        {
            value = value.TrimEnd('.');
            return value.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? value[4..] : value;
        }
    }

    private static TextBlock Text(string value, string fontSize, string foreground, int lines, bool reserveLines)
    {
        var text = new TextBlock
        {
            Text = value,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = lines
        };
        text.Bind(TextBlock.FontSizeProperty, text.GetResourceObservable(fontSize));
        text.Bind(TextBlock.ForegroundProperty, text.GetResourceObservable(foreground));
        if (reserveLines)
        {
            text.PropertyChanged += (_, change) =>
            {
                if (change.Property == TextBlock.LineHeightProperty) text.Height = text.LineHeight * lines;
            };
        }
        text.Bind(TextBlock.LineHeightProperty, text.GetResourceObservable("RokatChatLineHeight"));
        if (reserveLines) text.Height = text.LineHeight * lines;
        return text;
    }

    private Uri? PreviewUrl()
    {
        if (Message is not { IsDeleted: false, Kind: MessageKind.Text, Sequence: > 0, Content: { } content })
            return null;
        if (_previewUrlResolved && string.Equals(_previewUrlContent, content, StringComparison.Ordinal))
            return _previewUrl;

        _previewUrlContent = content;
        _previewUrlResolved = true;
        _previewUrl = null;
        if (!content.Contains("http", StringComparison.OrdinalIgnoreCase)) return null;

        _previewUrl = Markdown.Parse(content, LinkPipeline).Descendants<LinkInline>().Where(x => !x.IsImage)
            .Select(x => SafeMarkdownRenderer.IsSafeLink(x.Url ?? string.Empty, out var uri) &&
                         uri is
                         {
                             Scheme: "http" or "https", UserInfo.Length: 0,
                             AbsoluteUri.Length: <= LinkPreviewLimits.MaximumUrlLength
                         }
                ? uri
                : null)
            .FirstOrDefault(uri => uri is not null);
        return _previewUrl;
    }

    private void InvalidatePreviewUrl()
    {
        _previewUrlContent = null;
        _previewUrl = null;
        _previewUrlResolved = false;
    }

    private void ShowFallback()
    {
        if (Children.Count == 0 && PreviewUrl() is { } url)
            Children.Add(CreateCard(new LinkPreviewDto(url.AbsoluteUri, null, url.IdnHost,
                Strings.Get("UiPreviewUnavailable"), false), url).Card);
    }

    private void GeometryChanging()
    {
        RaiseEvent(new RoutedEventArgs(PreviewGeometryChangingEvent));
    }

    private void CancelLoad()
    {
        _revision++;
        _load?.Cancel();
        _load = null;
    }

    private void ClearCards()
    {
        if (Children.Count > 0) GeometryChanging();
        foreach (var card in Children.OfType<ContentControl>())
            if (card.Content is Panel body)
                foreach (var image in body.Children.OfType<Image>())
                    image.Source = null;
        Children.Clear();
        foreach (var image in _images) image.Dispose();
        _images.Clear();
    }

    private void Reset()
    {
        CancelLoad();
        _completed = false;
        ClearCards();
    }
}
