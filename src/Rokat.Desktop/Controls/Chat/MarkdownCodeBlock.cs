using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Lucide.Avalonia;
using Rokat.Desktop.Infrastructure.Presentation;
using Rokat.Desktop.Localization;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Displays selectable code with bounded background highlighting and an explicit clipboard action.</summary>
internal sealed class MarkdownCodeBlock : Border
{
    private readonly string _code;
    private readonly string? _language;
    private readonly SelectableTextBlock _text;
    private readonly Button _copy;
    private readonly LucideIcon _copyIcon;
    private CancellationTokenSource? _highlight;
    private DispatcherTimer? _copyFeedback;
    private bool _attached;
    private bool _copied;

    public MarkdownCodeBlock(SafeMarkdownView owner, string code, string? language)
    {
        _code = code;
        _language = language?.Split([' ', '\t', '{'], 2)[0];
        Margin = new Thickness(0, 3);
        Padding = new Thickness(0);
        BorderThickness = new Thickness(1);
        Bind(BackgroundProperty, owner.GetResourceObservable("RokatInsetBrush"));
        Bind(BorderBrushProperty, owner.GetResourceObservable("RokatBorderBrush"));
        Bind(CornerRadiusProperty, owner.GetResourceObservable("ControlCornerRadius"));
        var header = new DockPanel { LastChildFill = true };
        _copyIcon = new LucideIcon { Kind = LucideIconKind.Copy, Size = 14 };
        _copy = new Button
        {
            Classes = { "quiet", "iconButton" },
            Content = _copyIcon,
            Padding = new Thickness(6),
            MinHeight = 28,
            MinWidth = 28,
            BorderThickness = new Thickness(0),
            IsVisible = !owner.IsReadOnlyPreview
        };
        _copy.Bind(TemplatedControl.ForegroundProperty, owner.GetResourceObservable("RokatMutedBrush"));
        DockPanel.SetDock(_copy, Dock.Right);
        _copy.Click += async (_, _) => await CopyAsync();
        header.Children.Add(_copy);
        var label = new TextBlock
        {
            Text = string.IsNullOrEmpty(_language) ? "text" : _language,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeight.Medium,
            FontFamily = new FontFamily("Cascadia Mono,Consolas,monospace")
        };
        label.Bind(TextBlock.ForegroundProperty, owner.GetResourceObservable("RokatMutedBrush"));
        label.Bind(TextBlock.FontSizeProperty, owner.GetResourceObservable("RokatSecondaryFontSize"));
        header.Children.Add(label);
        _text = new SelectableTextBlock
        {
            Text = code,
            TextWrapping = TextWrapping.NoWrap,
            Background = Brushes.Transparent,
            FontFamily = new FontFamily("Cascadia Mono,Consolas,monospace"),
            Margin = new Thickness(12, 10, 12, 12)
        };
        _text.Bind(TextBlock.ForegroundProperty, owner.GetResourceObservable("RokatTextBrush"));
        _text.Bind(TextBlock.FontSizeProperty, owner.GetObservable(TemplatedControl.FontSizeProperty));
        _text.Bind(TextBlock.LineHeightProperty, owner.GetResourceObservable("RokatChatLineHeight"));
        var scroll = new ScrollViewer
        {
            Classes = { "markdownHorizontalScroll" },
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _text
        };
        var panel = new DockPanel();
        var headerFrame = new Border
        {
            Child = header,
            Padding = new Thickness(10, 4),
            BorderThickness = new Thickness(0, 0, 0, 1)
        };
        headerFrame.Bind(BorderBrushProperty, owner.GetResourceObservable("RokatBorderBrush"));
        DockPanel.SetDock(headerFrame, Dock.Top);
        panel.Children.Add(headerFrame);
        panel.Children.Add(scroll);
        Child = panel;
        ActualThemeVariantChanged += (_, _) =>
        {
            if (_attached && ActualThemeVariant is not null) UiEvent.Observe(StartHighlightingAsync());
        };
        RefreshLabel();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Strings.CultureMessenger.Register<MarkdownCodeBlock, Strings.CultureChangedMessage>(this,
            static (recipient, _) => recipient.OnCultureChanged());
        RefreshLabel();
        UiEvent.Observe(StartHighlightingAsync());
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        Strings.CultureMessenger.Unregister<Strings.CultureChangedMessage>(this);
        CancelHighlighting();
        _copyFeedback?.Stop();
        _copied = false;
        _text.Inlines?.Clear();
        _text.Text = _code;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnCultureChanged()
    {
        RefreshLabel();
    }

    private void RefreshLabel()
    {
        var label = Strings.Get(_copied ? "UiCopied" : "MarkdownCopyCode");
        _copyIcon.Kind = _copied ? LucideIconKind.Check : LucideIconKind.Copy;
        ToolTip.SetTip(_copy, label);
    }

    private async Task CopyAsync()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try
        {
            await clipboard.SetTextAsync(_code);
            if (!_attached) return;
            _copied = true;
            RefreshLabel();
            if (_copyFeedback is null)
            {
                _copyFeedback = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                _copyFeedback.Tick += (_, _) =>
                {
                    _copyFeedback.Stop();
                    _copied = false;
                    RefreshLabel();
                };
            }

            _copyFeedback.Stop();
            _copyFeedback.Start();
        }
        catch (Exception)
        {
            // Clipboard access can be temporarily unavailable while another application owns it.
        }
    }

    private void CancelHighlighting()
    {
        _highlight?.Cancel();
        _highlight = null;
    }

    private async Task StartHighlightingAsync()
    {
        CancelHighlighting();
        _text.Inlines?.Clear();
        _text.Text = _code;
        if (string.IsNullOrEmpty(_language) || _language is "text" or "plaintext" or "plain" or "txt") return;
        var request = new CancellationTokenSource();
        _highlight = request;
        // Theme inheritance can be cleared just before a visual is detached.
        var variant = ActualThemeVariant ?? ThemeVariant.Dark;
        while (variant.InheritVariant is not null) variant = variant.InheritVariant;
        var dark = variant == ThemeVariant.Dark;
        try
        {
            var tokens = await MarkdownSyntaxHighlighting.HighlightAsync(_code, _language, dark, request.Token)
                .ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!_attached || request.IsCancellationRequested || _highlight != request || tokens.Count == 0) return;
                var brushes = new Dictionary<string, IBrush>(StringComparer.Ordinal);
                _text.Text = null;
                var inlines = _text.Inlines!;
                foreach (var token in tokens)
                {
                    var run = new Run(_code.Substring(token.Start, token.Length));
                    if (token.Color is { } color)
                    {
                        if (!brushes.TryGetValue(color, out var brush))
                            brushes[color] = brush = new SolidColorBrush(Color.Parse(color));
                        run.Foreground = brush;
                    }

                    if (token.Bold) run.FontWeight = FontWeight.Bold;
                    if (token.Italic) run.FontStyle = FontStyle.Italic;
                    inlines.Add(run);
                }
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // A missing grammar or a malformed snippet leaves fully selectable plain code.
        }
        finally
        {
            // The field and its source are owned by the UI thread, including when the caller
            // has no synchronization context (headless rendering, design previews).
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_highlight == request) _highlight = null;
                request.Dispose();
            });
        }
    }
}
