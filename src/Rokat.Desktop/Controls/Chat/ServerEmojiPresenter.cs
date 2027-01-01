using Avalonia;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Rokat.Desktop.ViewModels.Chat;

namespace Rokat.Desktop.Controls.Chat;

/// <summary>Reserves an indivisible run for each server ID in the native editor layout and caret map.</summary>
public sealed class ServerEmojiPresenter : TextPresenter
{
    public static readonly StyledProperty<ServerEmojiCatalogViewModel?> CatalogProperty =
        ServerEmojiTextBox.CatalogProperty.AddOwner<ServerEmojiPresenter>();

    private readonly List<ChatEmojiView> _images = [];
    private double _width = double.PositiveInfinity;

    public ServerEmojiCatalogViewModel? Catalog
    {
        get => GetValue(CatalogProperty);
        set => SetValue(CatalogProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CatalogProperty) InvalidateTextLayout();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _width = availableSize.Width;
        return base.MeasureOverride(availableSize);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _width = Math.Ceiling(finalSize.Width);
        var size = base.ArrangeOverride(finalSize);
        if (_images.Count == 0) return size;

        var y = 0d;
        foreach (var line in TextLayout.TextLines)
        {
            var x = line.Start;
            foreach (var run in line.TextRuns)
            {
                if (run is EmojiRun emoji)
                    emoji.View.Arrange(new Rect(x, y + line.Baseline - emoji.Baseline, emoji.Size.Width, emoji.Size.Height));
                if (run is DrawableTextRun drawable) x += drawable.Size.Width;
            }

            y += line.Height;
        }

        return size;
    }

    protected override TextLayout CreateTextLayout()
    {
        var text = Text ?? string.Empty;
        var preedit = PreeditText ?? string.Empty;
        var caret = Math.Clamp(CaretIndex, 0, text.Length);
        if (preedit.Length != 0) text = text.Insert(caret, preedit);
        var tokens = Catalog is null ? [] : ServerEmojiText.Tokens(text).ToArray();
        while (_images.Count > tokens.Length)
        {
            var image = _images[^1];
            _images.RemoveAt(_images.Count - 1);
            VisualChildren.Remove(image);
            LogicalChildren.Remove(image);
        }

        if (tokens.Length == 0) return base.CreateTextLayout();

        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch, FontVariations);
        var normal = new GenericTextRunProperties(typeface, FontSize, foregroundBrush: Foreground, fontFeatures: FontFeatures);
        var start = preedit.Length > 0 ? caret : Math.Min(SelectionStart, SelectionEnd);
        var end = preedit.Length > 0 ? caret + preedit.Length : Math.Max(SelectionStart, SelectionEnd);
        var highlight = preedit.Length > 0
            ? new GenericTextRunProperties(typeface, FontSize, TextDecorations.Underline, Foreground, fontFeatures: FontFeatures)
            : ShowSelectionHighlight && SelectionForegroundBrush is not null
                ? new GenericTextRunProperties(typeface, FontSize, foregroundBrush: SelectionForegroundBrush, fontFeatures: FontFeatures)
                : normal;
        var source = new EditorSource(text, normal, highlight, start, end);
        var imageSize = Math.Ceiling(FontSize * 1.25);
        for (var i = 0; i < tokens.Length; i++)
        {
            if (i == _images.Count)
            {
                var image = new ChatEmojiView { IsHitTestVisible = false };
                _images.Add(image);
                LogicalChildren.Add(image);
                VisualChildren.Add(image);
            }

            var view = _images[i];
            view.Catalog = Catalog;
            view.Emoji = tokens[i].Key;
            view.ImageSize = imageSize;
            view.FontSize = FontSize;
            view.Measure(Size.Infinity);
            var bounds = new Size(Math.Max(view.DesiredSize.Width, imageSize), Math.Max(view.DesiredSize.Height, imageSize));
            source.Images.Add(tokens[i].Start, new EmojiRun(view, bounds, normal));
        }

        var paragraph = new GenericTextParagraphProperties(FlowDirection, TextAlignment, true, false, normal,
            TextWrapping, LineHeight, 0, LetterSpacing);
        return new TextLayout(source, paragraph, maxWidth: _width > 0 ? _width : double.PositiveInfinity);
    }

    /// <summary>The child view paints the image, including loading and deleted states, in the allotted space.</summary>
    private sealed class EmojiRun(ChatEmojiView view, Size size, TextRunProperties properties) : DrawableTextRun
    {
        public ChatEmojiView View => view;
        public override int Length => RokatEmojiText.ServerEmojiLength;
        public override TextRunProperties Properties => properties;
        public override Size Size => size;
        public override double Baseline => size.Height * .8;
        public override void Draw(DrawingContext drawingContext, Point origin) { }
    }

    /// <summary>Splits ordinary text only at selection, IME and image boundaries.</summary>
    private sealed class EditorSource(string text, TextRunProperties normal, TextRunProperties highlight,
        int highlightStart, int highlightEnd) : ITextSource
    {
        public SortedList<int, EmojiRun> Images { get; } = [];

        public TextRun? GetTextRun(int textSourceIndex)
        {
            if (textSourceIndex >= text.Length) return null;
            if (Images.TryGetValue(textSourceIndex, out var emoji)) return emoji;
            var end = text.Length;
            foreach (var position in Images.Keys)
            {
                if (position <= textSourceIndex) continue;
                end = position;
                break;
            }

            if (textSourceIndex < highlightStart) end = Math.Min(end, highlightStart);
            else if (textSourceIndex < highlightEnd) end = Math.Min(end, highlightEnd);
            return new TextCharacters(text.AsMemory(textSourceIndex, end - textSourceIndex),
                textSourceIndex >= highlightStart && textSourceIndex < highlightEnd ? highlight : normal);
        }
    }
}
