using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using CommunityToolkit.Mvvm.Messaging;
using Lucide.Avalonia;
using Rokat.Desktop.Controls.Loading;
using Rokat.Desktop.Infrastructure.Input;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Files;
using Rokat.Desktop.Services.Cache;
using Rokat.Desktop.Services.Images;

namespace Rokat.Desktop.Controls.Files;

/// <summary>Shows ten plain-text lines, expands within the message width, and opens a complete scoped file viewer.</summary>
public sealed partial class FileContentCard : UserControl
{
    private FileAttachmentDto? _file;
    private AttachmentPreviewLayouts? _layouts;
    private ContentPreviewLayout? _savedLayout;
    private Func<FileAttachmentDto, int?, Stream, CancellationToken, Task>? _read;
    private CancellationTokenSource? _request, _copy;
    private Views.Files.FileContentViewer? _viewer;
    private OverlayLayer? _layer;
    private Window? _window;
    private Control? _focusBeforeViewer;
    private ImageViewportObserver? _viewport;
    private bool _allowed, _visible, _expanded, _loaded, _failed, _canExpand;
    private string? _excerpt;
    private double _naturalWidth = 320;
    private double _collapsedTextWidth = double.NaN;
    private string? _measuredText;
    private double _measuredWidth = double.NaN, _measuredHeight;
    private int _measuredLimit;
    public event EventHandler? GeometryChanging;
    public event EventHandler? DownloadRequested;


    public bool IsCompact
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            ExcerptBorder.IsVisible = !value;
            CopyButton.IsVisible = !value && _file is not null && FileContentKinds.IsText(_file.FileName);
            ExpandButton.IsVisible = !value && (_expanded || _canExpand);
            if (value) CancelExcerpt();
            else TryLoad();
            InvalidateMeasure();
        }
    }

    public FileContentCard()
    {
        InitializeComponent();
        BodyText.PropertyChanged += (_, change) =>
        {
            if (change.Property != TextBlock.FontSizeProperty &&
                change.Property != TextBlock.LineHeightProperty && change.Property != TextBlock.FontFamilyProperty &&
                change.Property != TextBlock.FontStyleProperty && change.Property != TextBlock.FontWeightProperty &&
                change.Property != TextBlock.FontStretchProperty && change.Property != FlowDirectionProperty) return;
            GeometryChanging?.Invoke(this, EventArgs.Empty);
            _measuredText = null;
            _collapsedTextWidth = double.NaN;
            UpdateNaturalWidth();
            InvalidateMeasure();
        };
        BodyPanel.SizeChanged += (_, _) => RememberContentLayout();
        AttachedToVisualTree += (_, _) =>
        {
            Strings.CultureMessenger.Register<FileContentCard, Strings.CultureChangedMessage>(this,
                static (recipient, _) => recipient.OnCultureChanged());
            ClientCache.Shared.Clearing += OnCacheClearing;
            ClientCache.Shared.Cleared += OnCacheCleared;
            _viewport = new ImageViewportObserver(this, visible =>
            {
                _visible = visible;
                if (visible) TryLoad();
            });
            UpdateLabels();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            Strings.CultureMessenger.Unregister<Strings.CultureChangedMessage>(this);
            ClientCache.Shared.Clearing -= OnCacheClearing;
            ClientCache.Shared.Cleared -= OnCacheCleared;
            _viewport?.Dispose();
            _viewport = null;
            _visible = false;
            Clear();
        };
    }

    public void Configure(FileAttachmentDto? file, Func<FileAttachmentDto, int?, Stream, CancellationToken, Task>? read,
        bool allowed,
        AttachmentPreviewLayouts? layouts)
    {
        if (_file != file || _read != read || _allowed != allowed || !ReferenceEquals(_layouts, layouts))
        {
            var different = _file?.FileId != file?.FileId || _file?.AttachmentId != file?.AttachmentId;
            Clear();
            _savedLayout = layouts?.GetContent(file);
            if (different || !ReferenceEquals(_layouts, layouts))
            {
                _expanded = _savedLayout?.Expanded ?? false;
                _naturalWidth = _savedLayout?.NaturalWidth ?? 320;
            }

            _file = file;
            _read = read;
            _allowed = allowed;
        }

        _layouts = layouts;
        NameText.Text = file?.FileName;
        ToolTip.SetTip(NameText, file?.FileName);
        SizeText.Text = file is null ? string.Empty : AttachmentImageInfo.FormatSize(file.Size);
        CopyButton.IsVisible = !IsCompact && file is not null && FileContentKinds.IsText(file.FileName);
        DownloadButton.IsEnabled = ViewerButton.IsEnabled = ExpandButton.IsEnabled = CopyButton.IsEnabled = allowed;
        ApplyExpansion();
        UpdateLabels();
        TryLoad();
    }

    public void Clear()
    {
        CancelExcerpt();
        _copy?.Cancel();
        _copy = null;
        CloseViewer();
        _loaded = _failed = false;
        ErrorNotice.IsActive = false;
        _canExpand = false;
        _collapsedTextWidth = double.NaN;
        ExpandButton.IsVisible = false;
        _excerpt = null;
        BodyText.Text = null;
        BodyScroll.IsVisible = true;
        ApplyExpansion();
        UpdateStatus();
    }

    private void CancelExcerpt()
    {
        var request = _request;
        _request = null;
        LoadingState.SetIsLoading(BodyPanel, false);
        request?.Cancel();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (IsCompact)
        {
            ExpandButton.IsVisible = false;
            return base.MeasureOverride(new Size(Math.Min(320, availableSize.Width), availableSize.Height));
        }

        UpdateExpansionAvailability(Math.Max(1, Math.Min(320,
            double.IsFinite(availableSize.Width) ? availableSize.Width : 320) - 30));
        var width = Math.Max(0, Math.Min(_expanded ? Math.Max(320, _naturalWidth) : 320,
            double.IsFinite(availableSize.Width) ? availableSize.Width : 1000));
        BodyScroll.MaxWidth = Math.Max(0, width - 30);
        UpdateBodyHeight(Math.Max(1, width - 30));
        var size = base.MeasureOverride(new Size(width, availableSize.Height));
        return new Size(width, size.Height);
    }

    private void UpdateBodyHeight(double width)
    {
        // A recycled row may reserve its last frame while loading, but that frame
        // only describes one width and text scale. Loaded content can shrink again.
        BodyPanel.MinHeight = _expanded && !_loaded && _savedLayout is { } saved &&
                              Math.Abs(saved.TextWidth - width) < 0.5 &&
                              Math.Abs(saved.FontSize - BodyText.FontSize) < 0.01 &&
                              Math.Abs(saved.LineHeight - BodyText.LineHeight) < 0.01
            ? Math.Max(saved.Height, 180)
            : 180;
        if (!_loaded)
        {
            BodyScroll.Height = double.NaN;
            return;
        }

        var text = BodyText.Text ?? string.Empty;
        var limit = _expanded ? 480 : 180;
        if (_measuredText != text || !_measuredWidth.Equals(width) || _measuredLimit != limit)
        {
            using var layout = new TextLayout(text,
                new Typeface(BodyText.FontFamily, BodyText.FontStyle, BodyText.FontWeight, BodyText.FontStretch),
                BodyText.FontSize, BodyText.Foreground, textWrapping: TextWrapping.Wrap,
                flowDirection: BodyText.FlowDirection, maxWidth: width, lineHeight: BodyText.LineHeight,
                maxLines: _expanded
                    ? (int)Math.Ceiling(limit / BodyText.LineHeight) + 1
                    : FileContentKinds.CollapsedLines);
            _measuredText = text;
            _measuredWidth = width;
            _measuredLimit = limit;
            _measuredHeight = Math.Min(limit, layout.Height);
        }

        BodyScroll.Height = _measuredHeight;
    }

    private void TryLoad()
    {
        if (IsCompact || ClientCache.Shared.IsClearing || !_visible || !_allowed || _loaded || _failed ||
            _request is not null ||
            _file is not { } file ||
            !FileContentKinds.HasContent(file.FileName) || _read is not { } read) return;
        var request = _request = new CancellationTokenSource();
        UpdateStatus();
        _ = LoadAsync(file, read, request);
    }

    private async Task LoadAsync(FileAttachmentDto file,
        Func<FileAttachmentDto, int?, Stream, CancellationToken, Task> read,
        CancellationTokenSource request)
    {
        try
        {
            using var destination = new MemoryStream();
            await read(file, FileContentKinds.ExpandedLines, destination, request.Token);
            if (!ReferenceEquals(_request, request) || !_allowed) return;
            var text = Encoding.UTF8.GetString(destination.GetBuffer(), 0, checked((int)destination.Length));
            GeometryChanging?.Invoke(this, EventArgs.Empty);
            _excerpt = text;
            _collapsedTextWidth = double.NaN;
            UpdateNaturalWidth();
            _loaded = true;
            ApplyExpansion();
            ApplyExcerpt();
            var empty = string.IsNullOrWhiteSpace(text);
            BodyScroll.IsVisible = !empty;
            UpdateStatus();
            InvalidateMeasure();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (ReferenceEquals(_request, request))
            {
                GeometryChanging?.Invoke(this, EventArgs.Empty);
                _failed = true;
                UpdateStatus();
            }
        }
        finally
        {
            if (ReferenceEquals(_request, request)) _request = null;
            request.Dispose();
        }
    }

    private void OnExpandClick(object? sender, RoutedEventArgs args)
    {
        if (!_loaded || (!_expanded && !_canExpand)) return;
        GeometryChanging?.Invoke(this, EventArgs.Empty);
        _expanded = !_expanded;
        ApplyExpansion();
        ApplyExcerpt();
        _failed = false;
        BodyScroll.Offset = default;
        UpdateLabels();
        InvalidateMeasure();
        TryLoad();
    }

    private void UpdateNaturalWidth()
    {
        if (_excerpt is not { } text) return;
        // Measuring the live child with an infinite constraint invalidates the
        // virtual row's current layout. Measure text independently instead.
        using var layout = new TextLayout(text,
            new Typeface(BodyText.FontFamily, BodyText.FontStyle, BodyText.FontWeight, BodyText.FontStretch),
            BodyText.FontSize, BodyText.Foreground, textWrapping: TextWrapping.NoWrap,
            flowDirection: BodyText.FlowDirection, maxWidth: 1000, lineHeight: BodyText.LineHeight,
            maxLines: FileContentKinds.ExpandedLines);
        _naturalWidth = Math.Clamp(layout.Width + 32, 320, 1000);
    }

    private void UpdateExpansionAvailability(double textWidth)
    {
        if (!_loaded || _excerpt is not { } text) return;
        if (!_collapsedTextWidth.Equals(textWidth))
        {
            using var layout = new TextLayout(text.TrimEnd('\r', '\n'),
                new Typeface(BodyText.FontFamily, BodyText.FontStyle, BodyText.FontWeight, BodyText.FontStretch),
                BodyText.FontSize, BodyText.Foreground, textWrapping: TextWrapping.Wrap,
                flowDirection: BodyText.FlowDirection, maxWidth: textWidth, lineHeight: BodyText.LineHeight,
                maxLines: FileContentKinds.CollapsedLines + 1);
            _canExpand = layout.TextLines.Count > FileContentKinds.CollapsedLines;
            _collapsedTextWidth = textWidth;
        }

        ExpandButton.IsVisible = _expanded || _canExpand;
    }

    private void ApplyExcerpt()
    {
        if (_excerpt is not { } text) return;
        text = text.TrimEnd('\r', '\n');
        var length = text.Length;
        if (!_expanded)
        {
            var lines = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] == '\n' && i > 0 && text[i - 1] == '\r') continue;
                if (!(text[i] is '\r' or '\n' && ++lines == FileContentKinds.CollapsedLines)) continue;

                length = i;
                break;
            }
        }

        BodyText.Text = length == text.Length ? text : text[..length];
    }

    private void OnViewerClick(object? sender, RoutedEventArgs args)
    {
        if (!_allowed || _file is not { } file || _read is not { } read ||
            TopLevel.GetTopLevel(this) is not Window window) return;
        CloseViewer();
        var layer = OverlayLayer.GetOverlayLayer(this);
        if (layer is null) return;
        var viewer = _viewer = new Views.Files.FileContentViewer
        { Width = window.ClientSize.Width, Height = window.ClientSize.Height };
        _window = window;
        _layer = layer;
        _focusBeforeViewer = window.FocusManager.GetFocusedElement() as Control;
        viewer.Closed += OnViewerClosed;
        KeyboardNavigation.SetTabNavigation(viewer, KeyboardNavigationMode.Cycle);
        layer.Children.Add(viewer);
        window.AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel, true);
        window.PropertyChanged += OnWindowChanged;
        viewer.Open(file.FileName, FileContentKinds.IsText(file.FileName),
            (destination, token) => read(file, null, destination, token));
        viewer.Focus();
    }

    private void OnCopyClick(object? sender, RoutedEventArgs _) =>
        UiEvent.Observe(CopyContentAsync());

    private async Task CopyContentAsync()
    {
        if (!_allowed || _copy is not null || _file is not { } file || _read is not { } read ||
            TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        var request = _copy = new CancellationTokenSource();
        ErrorNotice.IsActive = false;
        CopyButton.IsEnabled = false;
        try
        {
            using var document =
                await FileContentDocument.LoadAsync((destination, token) => read(file, null, destination, token),
                    request.Token);
            var text = await document.ReadAllAsync(request.Token);
            if (request.IsCancellationRequested || !_allowed) return;

            await clipboard.SetTextAsync(text);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            if (!request.IsCancellationRequested)
            {
                ErrorNotice.EventKey = new object();
                ErrorNotice.IsActive = true;
            }
        }
        finally
        {
            if (ReferenceEquals(_copy, request))
            {
                _copy = null;
                CopyButton.IsEnabled = _allowed;
            }

            request.Dispose();
        }
    }

    private void OnDownloadClick(object? sender, RoutedEventArgs args)
    {
        if (_allowed) DownloadRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnViewerClosed(object? sender, EventArgs args)
    {
        CloseViewer();
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs args)
    {
        if (!ShortcutBindings.Matches(ShortcutAction.Dismiss, args, ShortcutDefaultModifiers.Any)) return;

        args.Handled = true;
        CloseViewer();
    }

    private void OnWindowChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (!(_window is not null && _viewer is not null && args.Property == TopLevel.ClientSizeProperty)) return;

        _viewer.Width = _window.ClientSize.Width;
        _viewer.Height = _window.ClientSize.Height;
    }

    private void CloseViewer()
    {
        if (_viewer is null) return;
        var viewer = _viewer;
        _viewer = null;
        viewer.Closed -= OnViewerClosed;
        viewer.Close();
        _layer?.Children.Remove(viewer);
        _layer = null;
        if (_window is not null)
        {
            _window.RemoveHandler(KeyDownEvent, OnWindowKeyDown);
            _window.PropertyChanged -= OnWindowChanged;
            _window = null;
        }

        var focus = _focusBeforeViewer;
        _focusBeforeViewer = null;
        if (focus is { IsEffectivelyVisible: true, IsEnabled: true }) focus.Focus();
    }

    private void OnCacheClearing()
    {
        Clear();
        UpdateLabels();
    }

    private void OnCacheCleared()
    {
        TryLoad();
    }

    private void OnCultureChanged()
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(UpdateLabels);
    }

    private void ApplyExpansion()
    {
        BodyText.MaxLines = _expanded ? 0 : FileContentKinds.CollapsedLines;
        // Reserve the excerpt before requesting it. Loading, empty and failed results
        // occupy the same frame; only an explicit expansion can grow the message.
        BodyPanel.MinHeight = 180;
        BodyScroll.MaxHeight = _expanded ? 480 : 180;
        BodyScroll.VerticalScrollBarVisibility = _expanded ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
    }

    private void RememberContentLayout()
    {
        if (!_loaded || !_allowed || _failed || _file is not { } file || BodyPanel.Bounds.Height <= 0) return;
        _savedLayout = new ContentPreviewLayout(_expanded, _naturalWidth, BodyPanel.Bounds.Height,
            BodyPanel.Bounds.Width,
            BodyText.FontSize, BodyText.LineHeight);
        _layouts?.RememberContent(file, _savedLayout);
    }

    private void UpdateLabels()
    {
        var label = Strings.Get(_expanded ? "FileContentCollapse" : "FileContentExpand");
        ToolTip.SetTip(ExpandButton, label);
        ExpandIcon.Kind = _expanded ? LucideIconKind.ChevronUp : LucideIconKind.ChevronDown;
        CopyButton.IsEnabled = _allowed && _copy is null;
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        string? key = null;
        if (!_allowed) key = "AttachmentUnavailable";

        else if (_failed) key = "UiPreviewUnavailable";
        else if (!_loaded) key = "FileContentLoading";
        else if (string.IsNullOrWhiteSpace(_excerpt))
            key = _file is { } file && FileContentKinds.IsArchive(file.FileName)
                ? "FileContentEmptyArchive"
                : "UiFileEmpty";
        StatusText.Classes.Set("errorMessage", !_allowed || _failed);
        StatusText.Text = key is null ? null : Strings.Get(key);
        StatusText.IsVisible = key is not null;
        var loading = _allowed && !_loaded && !_failed && _request is not null;
        LoadingState.SetKind(BodyPanel, LoadingSkeletonKind.Text);
        LoadingState.SetIsLoading(BodyPanel, loading);
        if (loading) StatusText.IsVisible = false;
    }
}
