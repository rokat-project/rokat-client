using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Messaging;
using Markdig;
using Markdig.Syntax;
using Rokat.Client.Core.Text;
using Rokat.Desktop.Localization;
using Rokat.Desktop.Models.Chat;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Renders messages and draft previews with native Rokat controls, parsing only visible Markdown content.</summary>
public sealed class SafeMarkdownView : ContentControl
{
    public static readonly StyledProperty<string?> MarkdownProperty =
        AvaloniaProperty.Register<SafeMarkdownView, string?>(nameof(Markdown));

    public static readonly StyledProperty<bool> IsLivePreviewProperty =
        AvaloniaProperty.Register<SafeMarkdownView, bool>(nameof(IsLivePreview));

    public static readonly StyledProperty<bool> IsReadOnlyPreviewProperty =
        AvaloniaProperty.Register<SafeMarkdownView, bool>(nameof(IsReadOnlyPreview));
    public static readonly StyledProperty<bool> UseMarkdownProperty =
        AvaloniaProperty.Register<SafeMarkdownView, bool>(nameof(UseMarkdown), true);

    public static readonly StyledProperty<IReadOnlyList<ProfileMention>?> ProfileMentionsProperty =
        AvaloniaProperty.Register<SafeMarkdownView, IReadOnlyList<ProfileMention>?>(nameof(ProfileMentions));

    public static readonly StyledProperty<ViewModels.Chat.ServerEmojiCatalogViewModel?> ServerEmojisProperty =
        AvaloniaProperty.Register<SafeMarkdownView, ViewModels.Chat.ServerEmojiCatalogViewModel?>(nameof(ServerEmojis));

    internal static readonly MarkdownPipeline ChatPipeline = CreateChatPipeline();

    private static MarkdownPipeline CreateChatPipeline()
    {
        // Enable only supported syntax; advanced defaults also enable unwanted math/diagrams.
        var builder = new MarkdownPipelineBuilder()
            .UseAutoLinks().UseAutoIdentifiers().UseCjkFriendlyEmphasis().UseEmojiAndSmiley(false)
            .UseEmphasisExtras().UseGridTables().UsePipeTables().UseTaskLists().UseYamlFrontMatter()
            .UseAbbreviations().UseCitations().UseFigures().UseFooters().UseFootnotes()
            .UseDefinitionLists().UseCustomContainers().UseAlertBlocks().UseMediaLinks()
            .UseSoftlineBreakAsHardlineBreak().UseGenericAttributes().UsePreciseSourceLocation();
        builder.InlineParsers.Insert(0, new ServerEmojiInlineParser());
        builder.InlineParsers.Insert(0, new ProfileMentionInlineParser());
        return builder.Build();
    }

    private readonly List<Visual> _visibilityAncestors = [];
    private SelectableTextBlock? _plain;
    private DispatcherTimer? _previewTimer;
    private MarkdownDocument? _document;
    private string? _parsedMarkdown;
    private string? _renderedMarkdown;
    private string? _fontSizeResource;
    private bool _attached;
    private bool _refreshQueued;
    private bool _recreateWhenQueued;
    private long _refreshRevision;

    internal bool UsesLargeEmoji { get; private set; }

    public ViewModels.Chat.ServerEmojiCatalogViewModel? ServerEmojis
    {
        get => GetValue(ServerEmojisProperty);
        set => SetValue(ServerEmojisProperty, value);
    }

    public IReadOnlyList<ProfileMention>? ProfileMentions
    {
        get => GetValue(ProfileMentionsProperty);
        set => SetValue(ProfileMentionsProperty, value);
    }

    /// <summary>Start of this displayed field within the original message content.</summary>
    internal int ProfileMentionOffset { get; init; }

    /// <summary>Preserves literal bot labels, including whitespace, without creating actions for URLs.</summary>
    internal bool IsPlainLabel { get; init; }

    public bool UseMarkdown
    {
        get => GetValue(UseMarkdownProperty);
        set => SetValue(UseMarkdownProperty, value);
    }

    /// <summary>Omits media actions and copy commands from a noninteractive confirmation preview.</summary>
    public bool IsReadOnlyPreview
    {
        get => GetValue(IsReadOnlyPreviewProperty);
        set => SetValue(IsReadOnlyPreviewProperty, value);
    }

    public bool IsLivePreview
    {
        get => GetValue(IsLivePreviewProperty);
        set => SetValue(IsLivePreviewProperty, value);
    }

    public string? Markdown
    {
        get => GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    static SafeMarkdownView()
    {
        MarkdownProperty.Changed.AddClassHandler<SafeMarkdownView>((view, _) => view.OnMarkdownChanged());
        ProfileMentionsProperty.Changed.AddClassHandler<SafeMarkdownView>((view, _) =>
        {
            if (view.Markdown?.Contains('@') != true) return;
            view.ReleaseContent();
            view.OnMarkdownChanged();
        });
        IsReadOnlyPreviewProperty.Changed.AddClassHandler<SafeMarkdownView>((view, _) =>
        {
            view.ReleaseContent();
            view.OnMarkdownChanged();
        });
        UseMarkdownProperty.Changed.AddClassHandler<SafeMarkdownView>((view, _) =>
        {
            view.ReleaseContent();
            view.OnMarkdownChanged();
        });
        ServerEmojisProperty.Changed.AddClassHandler<SafeMarkdownView>((view, _) =>
        {
            view.ReleaseContent();
            view.OnMarkdownChanged();
        });
    }

    public SafeMarkdownView()
    {
        Bind(FontSizeProperty, this.GetResourceObservable("RokatChatFontSize"));
        Bind(ForegroundProperty, this.GetResourceObservable("RokatTextBrush"));
        ActualThemeVariantChanged += (_, _) =>
        {
            if (_attached) QueueRefresh(true);
        };
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Strings.CultureMessenger.Register<SafeMarkdownView, Strings.CultureChangedMessage>(this,
            static (recipient, _) => recipient.OnCultureChanged());
        foreach (var ancestor in this.GetVisualAncestors())
        {
            ancestor.PropertyChanged += OnAncestorPropertyChanged;
            _visibilityAncestors.Add(ancestor);
        }

        Render();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        Strings.CultureMessenger.Unregister<Strings.CultureChangedMessage>(this);
        _refreshRevision++;
        _refreshQueued = false;
        _recreateWhenQueued = false;
        foreach (var ancestor in _visibilityAncestors) ancestor.PropertyChanged -= OnAncestorPropertyChanged;
        _visibilityAncestors.Clear();
        ReleaseContent();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty) return;
        if (IsVisible) Render();
        else ReleaseContent();
    }

    private void OnAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == IsVisibleProperty) QueueRefresh(false);
    }

    private void OnCultureChanged()
    {
        QueueRefresh(true);
    }

    private void QueueRefresh(bool recreate)
    {
        _recreateWhenQueued |= recreate;
        if (_refreshQueued) return;
        _refreshQueued = true;
        var revision = _refreshRevision;
        Dispatcher.UIThread.Post(() =>
        {
            if (revision != _refreshRevision) return;
            _refreshQueued = false;
            var rebuild = _recreateWhenQueued;
            _recreateWhenQueued = false;
            if (!_attached) return;
            if (rebuild || !IsEffectivelyVisible) ReleaseContent(rebuild && IsEffectivelyVisible);
            if (IsEffectivelyVisible) Render();
        }, DispatcherPriority.Loaded);
    }

    private void OnMarkdownChanged()
    {
        _previewTimer?.Stop();
        if (!_attached || !IsEffectivelyVisible) return;
        if (!IsLivePreview)
        {
            Render();
            return;
        }

        if (_previewTimer is null)
        {
            _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _previewTimer.Tick += (_, _) => Render();
        }

        _previewTimer.Start();
    }

    private void Render()
    {
        _previewTimer?.Stop();
        if (!_attached || !IsEffectivelyVisible) return;
        var source = Markdown;
        if (string.IsNullOrEmpty(source))
        {
            ReleaseContent();
            return;
        }

        if (_renderedMarkdown == source && Content is not null) return;
        UsesLargeEmoji = RokatEmojiText.IsSingleEmoji(source.Trim());
        if (!UseMarkdown && (IsPlainLabel || ProfileMentions is { Count: > 0 } ||
                             source.Contains("rokat://content?", StringComparison.OrdinalIgnoreCase)))
        {
            ReleaseContent();
            Content = new RokatMarkdownRenderer(this, source).RenderPlainText();
            _renderedMarkdown = source;
            return;
        }

        if (UsesLargeEmoji || !UseMarkdown || !SafeMarkdownRenderer.RequiresRichRendering(source, false))
        {
            var text = source.Trim();
            if (_plain is null)
            {
                ReleaseContent();
                _plain = new MarkdownTextBlock()
                {
                    TextWrapping = TextWrapping.Wrap,
                    Background = Brushes.Transparent
                };
                _plain.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("RokatTextBrush"));
                Content = _plain;
            }

            var size = UsesLargeEmoji ? "RokatChatSingleEmojiFontSize" : "RokatChatFontSize";
            if (_fontSizeResource != size)
            {
                _fontSizeResource = size;
                _plain.Bind(TextBlock.FontSizeProperty, this.GetResourceObservable(size));
                _plain.Bind(TextBlock.LineHeightProperty, this.GetResourceObservable(
                    UsesLargeEmoji ? "RokatChatSingleEmojiLineHeight" : "RokatChatLineHeight"));
                _plain.Padding = UsesLargeEmoji ? new Thickness(3) : default;
            }

            if (RokatEmojiText.MayContainEmoji(text.AsSpan()))
            {
                _plain.Text = string.Empty;
                _plain.Inlines!.Clear();
                RokatEmojiText.Write(this, text, run => _plain.Inlines.Add(run));
            }
            else
            {
                _plain.Text = text;
            }

            _renderedMarkdown = source;
            return;
        }

        if (_plain is not null) ReleaseContent();
        if (_parsedMarkdown != source || _document is null)
        {
            _document = MarkdownSource.From(this, source).Parse();
            _parsedMarkdown = source;
        }

        Content = new RokatMarkdownRenderer(this, source).Render(_document);
        _renderedMarkdown = source;
    }

    private void ReleaseContent(bool keepDocument = false)
    {
        _previewTimer?.Stop();
        Content = null;
        _plain = null;
        _renderedMarkdown = null;
        _fontSizeResource = null;
        if (keepDocument) return;
        _document = null;
        _parsedMarkdown = null;
    }
}
